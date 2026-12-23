using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Tamma.Api.Auth;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Chat;
using Tamma.Api.Services.PromptStore;
using Tamma.Api.Services.StatusAnswer;
using Tamma.Core;
using Tamma.Core.StatusAnswer;
using Tamma.Data;

namespace Tamma.Api.Endpoints;

/// <summary>
/// Story 39-19 (AC1 / D2 / D9) — read-only chat history projection endpoints:
/// <list type="bullet">
///   <item><c>GET /api/chat/conversations</c> — lists the authenticated user's own
///     orchestrator chat conversations.</item>
///   <item><c>GET /api/chat/conversations/{conversationId:guid}</c> — paginated
///     message history for one conversation owned by the caller.</item>
///   <item><c>GET /api/chat/sources/{kind}/{id}</c> — one source a status answer links to.</item>
/// </list>
///
/// <para>Caller identity ALWAYS derives from the authenticated <see cref="ClaimsPrincipal"/>
/// (never from query parameters). In SaaS mode, an empty/null ambient
/// <see cref="ITenantContext.TenantId"/> fails closed with <c>404 no_active_tenant</c>
/// BEFORE touching any repository.</para>
/// </summary>
public static class ChatEndpoints
{
    public static async Task<IResult> ListConversations(
        int? limit,
        ChatHistoryProjection projection,
        ITenantContext tenantContext,
        ClaimsPrincipal principal,
        CancellationToken ct)
    {
        if (tenantContext.TenantId is not Guid tenantId || tenantId == Guid.Empty)
        {
            return Results.NotFound(new { error = "no_active_tenant" });
        }

        var userId = ResolveUserId(principal);
        if (userId == Guid.Empty)
            return Results.Unauthorized();

        var items = await projection.ListConversationsAsync(tenantId, userId, limit ?? 50, ct).ConfigureAwait(false);
        return Results.Ok(new { items, count = items.Count });
    }

    public static async Task<IResult> GetConversation(
        Guid conversationId,
        long? cursor,
        int? limit,
        ChatHistoryProjection projection,
        ITenantContext tenantContext,
        ClaimsPrincipal principal,
        CancellationToken ct)
    {
        if (tenantContext.TenantId is not Guid tenantId || tenantId == Guid.Empty)
        {
            return Results.NotFound(new { error = "no_active_tenant" });
        }

        if (conversationId == Guid.Empty)
            return Results.BadRequest(new { error = "conversationId is required" });

        var userId = ResolveUserId(principal);
        if (userId == Guid.Empty)
            return Results.Unauthorized();

        var page = await projection.GetConversationAsync(
            tenantId, userId, conversationId, cursor, limit ?? 100, ct).ConfigureAwait(false);

        return Results.Ok(page);
    }

    /// <summary>
    /// <c>GET /api/chat/sources/{kind}/{id}</c> — one source a status answer links to, read again now
    /// with the caller's own access. 404 for one that does not exist and for one they may not see.
    /// </summary>
    public static async Task<IResult> GetSource(
        string kind,
        string id,
        IStatusAnswerSourceGatherer sources,
        ITenantContext tenantContext,
        ClaimsPrincipal principal,
        CancellationToken ct)
    {
        if (tenantContext.TenantId is not Guid tenantId || tenantId == Guid.Empty)
            return Results.NotFound(new { error = "no_active_tenant" });

        var userId = ResolveUserId(principal);
        if (userId == Guid.Empty)
            return Results.Unauthorized();

        // Routing decodes everything in the id but a slash.
        id = id.Replace("%2F", "/", StringComparison.OrdinalIgnoreCase);
        StatusSourceDetails? details;
        try
        {
            details = await sources.ReadSourceAsync(tenantId, userId, kind, id, ct).ConfigureAwait(false);
        }
        catch (TammaError error) when (DocumentAccess.CheckFailed(error) is { } failed)
        {
            return failed;
        }
        if (details is null)
            return Results.NotFound(new { error = "source_not_found" });

        var source = details.Record;
        return Results.Ok(new StatusSourceView(
            kind,
            StatusAnswerFormatter.Clean(source.Title),
            StatusAnswerFormatter.Clean(source.State),
            StatusAnswerWords.Status(source.State, source.WaitingOn, arabic: false),
            StatusAnswerFormatter.Clean(source.Summary),
            source.ChangedAt,
            source.WaitingOn is null ? null : StatusAnswerFormatter.Clean(source.WaitingOn),
            source.Repository is null ? null : StatusAnswerFormatter.Clean(source.Repository),
            source.IssueId is null ? null : StatusAnswerFormatter.Clean(source.IssueId),
            source.PullRequestNumber,
            details.Sections,
            details.Steps,
            details.Links));
    }

    /// <summary>
    /// What the source page shows. The text is cleaned and redacted as in the chat reply.
    /// <c>State</c> and <c>WaitingOn</c> are the raw codes; <c>StateText</c> says both in words.
    /// </summary>
    public sealed record StatusSourceView(
        string Kind, string Title, string State, string StateText, string Summary, DateTimeOffset? ChangedAt,
        string? WaitingOn, string? Repository, string? IssueId, int? PullRequestNumber,
        IReadOnlyList<StatusSourceSection> Sections, IReadOnlyList<StatusSourceStep> Steps, IReadOnlyList<StatusSourceLink> Links);

    internal static Guid ResolveUserId(ClaimsPrincipal principal)
    {
        var fromExt = principal.GetUserId();
        if (fromExt is Guid g && g != Guid.Empty)
            return g;

        var raw = principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
            ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? principal.FindFirst("userId")?.Value;

        return Guid.TryParse(raw, out var parsed) ? parsed : Guid.Empty;
    }
}
