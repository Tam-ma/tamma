using System.Collections.Concurrent;
using System.Security.Claims;
using Tamma.Activities.Documents;
using Tamma.Api.Auth;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.Chat;
using Tamma.Api.Services.Documents;
using Tamma.Core;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Access;

/// <summary>What a waiting document decision or an escalation is about, from its own stored event.</summary>
public sealed record DecisionSubject(string? IssueId, Guid? DocumentId, string? Repository);

/// <summary>
/// Who may read a document, for every place that shows one: the document and task graph endpoints,
/// the document decisions, the Orchestrator's tools, status answers and their source pages.
/// <list type="bullet">
///   <item>The repository is the one saved with the document and the one in its own issue id, else those
///     its own event names. Never one the caller or a model gives. The person must be able to read each.</item>
///   <item>A document with no repository is open to the organization's members.</item>
///   <item>One whose repository can't be told is for admins and owners.</item>
///   <item>A null viewer is the engine: no limit.</item>
///   <item>A check that cannot be made throws <see cref="CheckFailedCode"/>, which endpoints answer with 503.</item>
/// </list>
/// Callers answer "may not read" exactly as they answer "does not exist".
/// </summary>
public sealed class DocumentAccess(ITaskAudienceResolver audience, IEventRepository events, ILogger<DocumentAccess>? logger = null)
{
    public const string CheckFailedCode = "DOCUMENT.ACCESS_CHECK_FAILED";

    /// <summary>What each event says, read once per request: this object lives as long as one.</summary>
    private readonly ConcurrentDictionary<Guid, RepositoryScope> _eventScopes = new();

    /// <summary>
    /// Whose access counts: the person, or null for the engine's service key and the Orchestrator.
    /// Anyone else without a readable id is nobody and reads nothing.
    /// </summary>
    public static Guid? Viewer(ClaimsPrincipal principal) =>
        principal.HasClaim("scope", "service")
        || principal.HasClaim(ApprovalChannels.PrincipalTypeClaim, ApprovalChannels.OrchestratorPrincipalType)
            ? null
            : principal.GetUserId() ?? Guid.Empty;

    public Task<bool> CanReadAsync(Guid? viewer, DocumentInstance document) =>
        CheckedAsync(async () =>
        {
            if (viewer is not Guid person) return true;
            if (document.TenantId is not Guid tenantId) return false;
            return await CanSeeAsync(person, tenantId, await ScopeOfAsync(document).ConfigureAwait(false), document.IssueId, document.Id)
                .ConfigureAwait(false);
        }, logger);

    public async Task<IReadOnlyList<DocumentInstance>> ReadableAsync(Guid? viewer, IReadOnlyList<DocumentInstance>? documents)
    {
        if (documents is null) return [];
        if (viewer is null) return documents;
        var readable = new List<DocumentInstance>();
        foreach (var document in documents)
            if (await CanReadAsync(viewer, document).ConfigureAwait(false)) readable.Add(document);
        return readable;
    }

    /// <summary>
    /// Whether the person may read the document a task is about. For one that is not stored, what the task
    /// itself names counts; without that, its repository can't be told.
    /// </summary>
    public Task<bool> CanReadTaskDocumentAsync(
        Guid person, Guid tenantId, Guid documentId, string? issueId, string? repository, IDocumentInstanceRepository documents, CancellationToken ct) =>
        CheckedAsync(async () =>
        {
            if (await documents.GetByIdAsync(tenantId, documentId, ct).ConfigureAwait(false) is { } document)
                return await CanReadAsync(person, document).ConfigureAwait(false);
            var scope = RepositoryNames.Scope(repository, issueId);
            return await CanSeeAsync(person, tenantId, scope.Names.Count > 0 ? scope : RepositoryScope.Unknown, issueId, documentId).ConfigureAwait(false);
        }, logger);

    /// <summary>
    /// The documents the answer may name: <paramref name="documents"/> themselves, and those they refer to
    /// (parent, superseded, reviewed) that the viewer may read. Null when there is no limit.
    /// </summary>
    public Task<IReadOnlySet<Guid>?> NameableAsync(
        Guid? viewer, IReadOnlyList<DocumentInstance> documents, IDocumentInstanceRepository store, CancellationToken ct) =>
        CheckedAsync<IReadOnlySet<Guid>?>(async () =>
        {
            if (viewer is null) return null;
            var nameable = documents.Select(d => d.Id).ToHashSet();
            var others = documents.SelectMany(d => new[] { d.ParentDocumentId, d.SupersedesDocumentId, LineageAssembler.ReviewSubject(d) })
                .OfType<Guid>().Where(id => !nameable.Contains(id)).Distinct().ToList();
            var tenantId = documents.FirstOrDefault()?.TenantId ?? Guid.Empty;
            foreach (var id in others)
                if (await store.GetByIdAsync(tenantId, id, ct).ConfigureAwait(false) is { } other && await CanReadAsync(viewer, other).ConfigureAwait(false))
                    nameable.Add(id);
            return nameable;
        }, logger);

    /// <summary>What the decision session is about, or null when its document is not stored or the viewer may not read it.</summary>
    public Task<DecisionSubject?> DecisionAsync(Guid? viewer, Guid tenantId, Guid sessionId, IDocumentInstanceRepository documents, CancellationToken ct) =>
        SubjectAsync(viewer, tenantId, ApprovalEvents.Requested, "sessionId", sessionId.ToString("D"), documents, needsDocument: true, ct);

    /// <summary>What the escalation is about, or null when there is none the viewer may read.</summary>
    public Task<DecisionSubject?> EscalationAsync(Guid? viewer, Guid tenantId, string escalationId, IDocumentInstanceRepository documents, CancellationToken ct) =>
        SubjectAsync(viewer, tenantId, ApprovalEvents.EscalationTriggered, "escalationId", escalationId, documents, needsDocument: false, ct);

    /// <summary>The 503 for a check that could not be made, or null when it is another error.</summary>
    public static IResult? CheckFailed(TammaError error) => error.Code != CheckFailedCode ? null
        : Results.Json(new { error = "access_check_failed", code = error.Code, detail = error.Message, retryable = true },
            statusCode: StatusCodes.Status503ServiceUnavailable);

    /// <summary>Runs an endpoint's read, and answers 503 when access could not be checked.</summary>
    internal static async Task<IResult> AnswerAsync(Func<Task<IResult>> read)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (TammaError error) when (CheckFailed(error) is { } failed)
        {
            return failed;
        }
    }

    internal static async Task<T> CheckedAsync<T>(Func<Task<T>> check, ILogger? logger = null)
    {
        try
        {
            return await check().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not TammaError { Code: CheckFailedCode })
        {
            logger?.LogWarning(ex, "An access check failed; nothing was read");
            throw new TammaError(CheckFailedCode, "Access could not be checked, so nothing was read. Try again.",
                new Dictionary<string, object?> { ["cause"] = ex.GetType().Name }, retryable: true);
        }
    }

    private Task<DecisionSubject?> SubjectAsync(
        Guid? viewer, Guid tenantId, string type, string tag, string value, IDocumentInstanceRepository documents, bool needsDocument, CancellationToken ct) =>
        CheckedAsync(async () =>
        {
            var rows = await events.ListByTagAsync(tenantId, type, tag, value).ConfigureAwait(false) ?? [];
            DecisionSubject? subject = null;
            foreach (var row in rows)
            {
                var (tags, data) = (ChatHistoryProjection.ParseObject(row.Tags), ChatHistoryProjection.ParseObject(row.Data));
                var issueId = ChatHistoryProjection.TryGetString(tags, "issueId") ?? ChatHistoryProjection.TryGetString(data, "issueId");
                var documentId = ChatHistoryProjection.TryGetGuid(tags, "documentId") ?? ChatHistoryProjection.TryGetGuid(data, "documentId");
                var scope = EventAccess.ScopeOf(row);
                if (documentId is Guid id && await documents.GetByIdAsync(tenantId, id, ct).ConfigureAwait(false) is { } document)
                {
                    if (!await CanReadAsync(viewer, document).ConfigureAwait(false)) return null;
                    issueId = document.IssueId;
                    // The document was just checked; its request may name another repository, checked below.
                    if (scope.Names.Count == 0) scope = await ScopeOfAsync(document).ConfigureAwait(false);
                }
                else if (needsDocument && viewer is not null) return null;
                else if (documentId is not null && scope.Names.Count == 0) scope = RepositoryScope.Unknown;
                if (viewer is Guid person && !await CanSeeAsync(person, tenantId, scope, issueId, documentId).ConfigureAwait(false)) return null;
                subject ??= new DecisionSubject(issueId, documentId, scope.First);
            }
            return subject;
        }, logger);

    private async Task<bool> CanSeeAsync(Guid person, Guid tenantId, RepositoryScope scope, string? issueId, Guid? documentId)
    {
        if (scope.Names.Count == 0)
            return await audience.CanSeeAsync(person, new TaskRef(tenantId, null, null, issueId, DocumentId: documentId, RepositoryUnknown: scope.CannotTell))
                .ConfigureAwait(false);
        foreach (var name in scope.Names)
            if (!await audience.CanSeeAsync(person, new TaskRef(tenantId, null, name, issueId, DocumentId: documentId)).ConfigureAwait(false))
                return false;
        return true;
    }

    private async Task<RepositoryScope> ScopeOfAsync(DocumentInstance document)
    {
        var own = RepositoryNames.Scope(document.Repository, document.IssueId);
        // An empty name says the run that wrote it had no repository. No name says that was not recorded:
        // then the event must name one, or nobody can tell.
        if (own.Names.Count > 0 || document.Repository is not null) return own;
        if (document.CorrelatingEventId is not Guid eventId) return RepositoryScope.Unknown;
        if (!_eventScopes.TryGetValue(eventId, out var said))
            _eventScopes[eventId] = said = await events.GetByIdAsync(eventId).ConfigureAwait(false) is { } evt
                ? EventAccess.ScopeOf(evt) : RepositoryScope.Unknown;
        return said.Names.Count > 0 ? said : RepositoryScope.Unknown;
    }
}
