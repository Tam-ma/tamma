using System.Text.Json;
using Tamma.Api.Services.Chat;
using Tamma.Api.Services.Orchestrator;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Access;

/// <summary>
/// Which stored events and workflow runs a person may read, for the Orchestrator's tools and its chats:
/// <list type="bullet">
///   <item>an event that belongs to one person (a chat turn, a tool call for them) is theirs alone, unless it
///   names a repository registered in the organization that they may not read;</item>
///   <item>one that names a repository is for the people who may read that repository;</item>
///   <item>one that names no repository is for the organization's admins and owners.</item>
/// </list>
/// A check that cannot be made throws <see cref="DocumentAccess.CheckFailedCode"/>.
/// </summary>
public sealed class EventAccess(IRepoAccessEvaluator access, IEventRepository events)
{
    private const int PageSize = 200;

    public static IReadOnlyList<string> RepositoriesOf(DomainEvent evt) =>
        RepositoriesOf(ChatHistoryProjection.ParseObject(evt.Tags), ChatHistoryProjection.ParseObject(evt.Data));

    /// <summary>Every repository the event names, by itself or in its issue id.</summary>
    public static IReadOnlyList<string> RepositoriesOf(Dictionary<string, JsonElement> tags, Dictionary<string, JsonElement> data)
    {
        var names = new List<string?>();
        foreach (var map in new[] { tags, data })
        {
            foreach (var key in RepositoryKeys)
                names.Add(RepositoryNames.Read(ChatHistoryProjection.TryGetString(map, key)));
            names.Add(RepositoryNames.InIssue(ChatHistoryProjection.TryGetString(map, "issueId")));
        }
        return names.Where(RepositoryNames.IsFullName).Select(n => n!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>What the event says: the repositories it names, none, or that it can't be told.</summary>
    public static RepositoryScope ScopeOf(DomainEvent evt) => ScopeOf(evt.Tags, evt.Data);

    private static RepositoryScope ScopeOf(string? tagsJson, string? dataJson)
    {
        if (!IsObject(tagsJson) || !IsObject(dataJson)) return RepositoryScope.Unknown;
        var (tags, data) = (ChatHistoryProjection.ParseObject(tagsJson), ChatHistoryProjection.ParseObject(dataJson));
        if (RepositoriesOf(tags, data) is { Count: > 0 } names) return new RepositoryScope(names);
        foreach (var map in new[] { tags, data })
        {
            if (RepositoryKeys.Any(key => map.TryGetValue(key, out var value)
                    && (value.ValueKind == JsonValueKind.String ? !string.IsNullOrWhiteSpace(value.GetString()) : value.ValueKind != JsonValueKind.Null))
                || RepositoryNames.IsMadeFromARepository(ChatHistoryProjection.TryGetString(map, "issueId")))
                return RepositoryScope.Unknown;
        }
        return RepositoryScope.None;

        static bool IsObject(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return true;
            try
            {
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.ValueKind == JsonValueKind.Object;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }

    private static readonly string[] RepositoryKeys = ["repository", "repo", "repoKey", "repoFullName"];
    private static readonly string[] ScopeKeys = [.. RepositoryKeys, "issueId"];

    /// <summary>Whether the person is an admin or owner: what names no repository is theirs to read.</summary>
    public Task<bool> CanReadUnnamedAsync(Guid viewer, Guid tenantId, CancellationToken ct) =>
        DocumentAccess.CheckedAsync(async () => RepoAccessLevels.IsAtLeast(
            await access.GetEffectiveAccessLevelAsync(viewer, tenantId, null, null, ct).ConfigureAwait(false), RepoAccessLevels.Admin));

    public async Task<bool> CanReadAsync(Guid viewer, Guid tenantId, DomainEvent evt, CancellationToken ct)
    {
        var (tags, data) = (ChatHistoryProjection.ParseObject(evt.Tags), ChatHistoryProjection.ParseObject(evt.Data));
        if (OwnerOf(tags, data) is { } owner)
            return Guid.TryParse(owner, out var id) && id == viewer
                && await CanReadOwnAsync(viewer, tenantId, RepositoriesOf(tags, data), ct).ConfigureAwait(false);
        return RepositoriesOf(tags, data) is { Count: > 0 } repositories
            ? await CanReadAllAsync(viewer, tenantId, repositories, ct).ConfigureAwait(false)
            : await CanReadUnnamedAsync(viewer, tenantId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The newest events the person may read, up to <paramref name="limit"/>, from before
    /// <paramref name="cursor"/>. Reads on until it has them or the searched range ends.
    /// </summary>
    public async Task<IReadOnlyList<DomainEvent>> NewestReadableAsync(
        Guid viewer, Guid tenantId, EventSearch search, long? cursor, int limit, CancellationToken ct) =>
        (await ReadableAsync(viewer, tenantId, search, cursor, limit, int.MaxValue, ct).ConfigureAwait(false)).Rows;

    /// <summary>
    /// The same, looking through at most <paramref name="maxRows"/> events. The database already leaves out
    /// what the person certainly may not read, and each row is still checked here.
    /// </summary>
    public async Task<ReadableEvents> ReadableAsync(
        Guid viewer, Guid tenantId, EventSearch search, long? cursor, int limit, int maxRows, CancellationToken ct)
    {
        var scope = await DocumentAccess.CheckedAsync(() => access.GetReadScopeAsync(viewer, tenantId, ct)).ConfigureAwait(false);
        var reader = new EventReader(viewer, scope?.HiddenRepositories ?? []);
        return await ReadableAsync(viewer, tenantId,
            (before, size) => events.ListForReaderAsync(tenantId, search, reader, before, size, ct), cursor, limit, maxRows, ct).ConfigureAwait(false);
    }

    /// <summary>The same over any list of events that is read newest first, before a sequence number.</summary>
    public async Task<ReadableEvents> ReadableAsync(
        Guid viewer, Guid tenantId, Func<long?, int, Task<IReadOnlyList<DomainEvent>>> read, long? cursor, int limit, int maxRows, CancellationToken ct)
    {
        var readable = new List<DomainEvent>();
        for (var seen = 0; ;)
        {
            ct.ThrowIfCancellationRequested();
            var rows = await read(cursor, PageSize).ConfigureAwait(false) ?? [];
            foreach (var row in rows)
            {
                if (!await CanReadAsync(viewer, tenantId, row, ct).ConfigureAwait(false)) continue;
                readable.Add(row);
                if (readable.Count == limit) return new ReadableEvents(readable, row.SequenceNumber);
            }
            if (rows.Count < PageSize) return new ReadableEvents(readable, null);
            cursor = rows[^1].SequenceNumber;
            if ((seen += rows.Count) >= maxRows)
                return new ReadableEvents(readable, (await read(cursor, 1).ConfigureAwait(false))?.Count > 0 ? cursor : null);
        }
    }

    /// <summary>
    /// Whether the person may read a workflow run, for every place that shows one. The engine's own read
    /// knows no organization or person, so the repository is the one in the run's own start record, looked
    /// up by the run's id in this organization. A start without a repository is for the person who started
    /// it, admins and owners.
    /// <para>A run started by a GitHub event, a schedule or the main loop has no start record. Then all of
    /// its own events count: the person needs access to every repository they name. When they name none, or
    /// one of them can't be told, it is for admins and owners. A run no event of this organization names is
    /// nobody's to read.</para>
    /// </summary>
    public async Task<bool> CanReadRunAsync(Guid viewer, Guid tenantId, string instanceId, CancellationToken ct) =>
        (await ReadableRunsAsync(viewer, tenantId, [instanceId], ct).ConfigureAwait(false)).Contains(instanceId);

    /// <summary>The runs among <paramref name="instanceIds"/> the person may read, with one look-up for all of them.</summary>
    public Task<IReadOnlySet<string>> ReadableRunsAsync(
        Guid viewer, Guid tenantId, IReadOnlyCollection<string> instanceIds, CancellationToken ct) =>
        DocumentAccess.CheckedAsync<IReadOnlySet<string>>(async () =>
        {
            var readable = new HashSet<string>(StringComparer.Ordinal);
            var ids = instanceIds.Distinct(StringComparer.Ordinal).ToList();
            if (ids.Count == 0) return readable;
            var starts = await events.ListByRunsAsync(tenantId, ids, StartTypes, ct).ConfigureAwait(false);
            var others = ids.Where(id => starts?.ContainsKey(id) != true).ToList();
            var said = others.Count == 0 ? null : await events.ListRunFieldsAsync(tenantId, others, ScopeKeys, ct).ConfigureAwait(false);
            foreach (var id in ids)
            {
                if (starts?.GetValueOrDefault(id) is { Count: > 0 } started
                        ? await CanReadStartedAsync(viewer, tenantId, started, ct).ConfigureAwait(false)
                        : said?.GetValueOrDefault(id) is { Count: > 0 } fields && await CanReadSaidAsync(viewer, tenantId, fields, ct).ConfigureAwait(false))
                    readable.Add(id);
            }
            return readable;
        });

    private async Task<bool> CanReadStartedAsync(Guid viewer, Guid tenantId, IReadOnlyList<DomainEvent> starts, CancellationToken ct)
    {
        var repositories = starts.SelectMany(RepositoriesOf).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (repositories.Count > 0)
            return await CanReadAllAsync(viewer, tenantId, repositories, ct).ConfigureAwait(false);
        foreach (var start in starts)
            if (await CanReadAsync(viewer, tenantId, start, ct).ConfigureAwait(false)) return true;
        return false;
    }

    private async Task<bool> CanReadSaidAsync(Guid viewer, Guid tenantId, IReadOnlyList<EventFields> said, CancellationToken ct)
    {
        var scopes = said.Select(e => ScopeOf(e.Tags, e.Data)).ToList();
        var names = scopes.SelectMany(s => s.Names).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return names.Count == 0 || scopes.Any(s => s.CannotTell)
            ? await CanReadUnnamedAsync(viewer, tenantId, ct).ConfigureAwait(false)
            : await CanReadAllAsync(viewer, tenantId, names, ct).ConfigureAwait(false);
    }

    private static readonly string[] StartTypes = [ChatEvents.WorkflowInitiated, OrchestratorEvents.WorkflowDispatched];

    /// <summary>The records of a run's start, by the run's id.</summary>
    public static async Task<IReadOnlyList<DomainEvent>> StartsOfAsync(IEventRepository events, Guid tenantId, string instanceId, CancellationToken ct) =>
        (await events.ListByRunsAsync(tenantId, [instanceId], StartTypes, ct).ConfigureAwait(false))?.GetValueOrDefault(instanceId) ?? [];

    private static string? OwnerOf(Dictionary<string, JsonElement> tags, Dictionary<string, JsonElement> data) =>
        ChatHistoryProjection.TryGetString(tags, "userId")
        ?? ChatHistoryProjection.TryGetString(tags, "actingUserId")
        ?? ChatHistoryProjection.TryGetString(data, "initiatedBy");

    /// <summary>
    /// Whether the person's own event stays theirs: not when it names a registered repository they may not
    /// read. A name that is not registered hides nothing from them.
    /// </summary>
    public Task<bool> CanReadOwnAsync(Guid viewer, Guid tenantId, IReadOnlyList<string> repositories, CancellationToken ct) =>
        DocumentAccess.CheckedAsync(async () =>
        {
            if (repositories.Count == 0 || await CanReadAllAsync(viewer, tenantId, repositories, ct).ConfigureAwait(false)) return true;
            // Without a role nothing says which names are registered.
            return await access.GetReadScopeAsync(viewer, tenantId, ct).ConfigureAwait(false) is { Role: not null } scope
                && !repositories.Any(name => scope.HiddenRepositories.Contains(name, StringComparer.OrdinalIgnoreCase));
        });

    private Task<bool> CanReadAllAsync(Guid viewer, Guid tenantId, IReadOnlyList<string> repositories, CancellationToken ct) =>
        DocumentAccess.CheckedAsync(async () =>
        {
            foreach (var repository in repositories)
                if (string.IsNullOrEmpty(await access.GetEffectiveAccessLevelAsync(viewer, tenantId, null, repository, ct).ConfigureAwait(false)))
                    return false;
            return true;
        });
}

/// <summary>Events a person may read, and where to go on from. Null when there are no older ones to look at.</summary>
public sealed record ReadableEvents(IReadOnlyList<DomainEvent> Rows, long? NextCursor);
