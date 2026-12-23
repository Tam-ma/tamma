using System.Security.Claims;
using Tamma.Activities.Documents;
using Tamma.Api.Auth;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.Chat;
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
///   <item>The repository is the one in the document's own issue id, else the one its own event names.
///     Never one the caller or a model gives.</item>
///   <item>A document with no repository is open to the organization's members.</item>
///   <item>A null viewer is the engine: no limit.</item>
///   <item>A check that cannot be made throws <see cref="CheckFailedCode"/>, which endpoints answer with 503.</item>
/// </list>
/// Callers answer "may not read" exactly as they answer "does not exist".
/// </summary>
public sealed class DocumentAccess(ITaskAudienceResolver audience, IEventRepository events, ILogger<DocumentAccess>? logger = null)
{
    public const string CheckFailedCode = "DOCUMENT.ACCESS_CHECK_FAILED";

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
            return await CanSeeAsync(person, tenantId, await RepositoryOfAsync(document).ConfigureAwait(false), document.IssueId, document.Id)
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

    /// <summary>What the decision session is about, or null when there is none the viewer may read.</summary>
    public Task<DecisionSubject?> DecisionAsync(Guid? viewer, Guid tenantId, Guid sessionId, IDocumentInstanceRepository documents, CancellationToken ct) =>
        SubjectAsync(viewer, tenantId, ApprovalEvents.Requested, "sessionId", sessionId.ToString("D"), documents, ct);

    /// <summary>What the escalation is about, or null when there is none the viewer may read.</summary>
    public Task<DecisionSubject?> EscalationAsync(Guid? viewer, Guid tenantId, string escalationId, IDocumentInstanceRepository documents, CancellationToken ct) =>
        SubjectAsync(viewer, tenantId, ApprovalEvents.EscalationTriggered, "escalationId", escalationId, documents, ct);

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
        Guid? viewer, Guid tenantId, string type, string tag, string value, IDocumentInstanceRepository documents, CancellationToken ct) =>
        CheckedAsync(async () =>
        {
            var rows = await events.ListByTagAsync(tenantId, type, tag, value).ConfigureAwait(false) ?? [];
            DecisionSubject? subject = null;
            foreach (var row in rows)
            {
                var (tags, data) = (ChatHistoryProjection.ParseObject(row.Tags), ChatHistoryProjection.ParseObject(row.Data));
                var issueId = ChatHistoryProjection.TryGetString(tags, "issueId") ?? ChatHistoryProjection.TryGetString(data, "issueId");
                var documentId = ChatHistoryProjection.TryGetGuid(tags, "documentId") ?? ChatHistoryProjection.TryGetGuid(data, "documentId");
                var repository = EventAccess.RepositoriesOf(tags, data).FirstOrDefault();
                if (documentId is Guid id && await documents.GetByIdAsync(tenantId, id, ct).ConfigureAwait(false) is { } document)
                {
                    if (!await CanReadAsync(viewer, document).ConfigureAwait(false)) return null;
                    (issueId, repository) = (document.IssueId, await RepositoryOfAsync(document).ConfigureAwait(false) ?? repository);
                }
                if (viewer is Guid person && !await CanSeeAsync(person, tenantId, repository, issueId, documentId).ConfigureAwait(false)) return null;
                subject ??= new DecisionSubject(issueId, documentId, repository);
            }
            return subject;
        }, logger);

    private Task<bool> CanSeeAsync(Guid person, Guid tenantId, string? repository, string? issueId, Guid? documentId) =>
        audience.CanSeeAsync(person, new TaskRef(tenantId, null, repository, issueId, DocumentId: documentId));

    private async Task<string?> RepositoryOfAsync(DocumentInstance document)
    {
        if (RepositoryNames.InIssue(document.IssueId) is { } own) return own;
        return document.CorrelatingEventId is Guid eventId && await events.GetByIdAsync(eventId).ConfigureAwait(false) is { } evt
            ? EventAccess.RepositoriesOf(evt).FirstOrDefault()
            : null;
    }
}
