using Tamma.Core.Acceptance;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tamma.Api.Services.Git;
using Tamma.Core.Logging;
using Tamma.Core.Requirements;
using Tamma.Platforms.Abstractions;

namespace Tamma.Api.Services.Webhooks.Handlers;

/// <summary>
/// Answers posted on the issue resume the clarification wait. When the cycle asks clarifying
/// questions it posts them on the issue and waits (<c>WaitForDocumentInputActivity</c>, which
/// arms an <c>issue-reply-{tenant}-{repo}-{issue}</c> bookmark). This handler forwards a
/// person's new comment on that issue to the engine's
/// <c>POST /elsa/api/adl/issue-reply/resume</c>, which resumes the wait with the comment as
/// the answers.
///
/// <para>Bindings: GitHub / Gitea / Forgejo <c>issue_comment.created</c>, GitLab <c>note</c>
/// (Note Hook) on an <c>Issue</c>.</para>
///
/// <para><b>Ignored:</b> Tamma's own comments (every issue comment Tamma posts carries
/// <see cref="TammaCommentMarker"/>, and the credential's own login is excluded too), bot
/// accounts (<c>type: Bot</c>, a <c>[bot]</c> login, or GitLab <c>user.bot</c>), comments on
/// pull / merge requests, edits and deletions, trivial comments ("+1", emoji, fewer than
/// <see cref="IssueReplyPolicy.MinimumAnswerCharacters"/> letters or digits), comments from
/// anyone who is not the issue author or a collaborator with write access
/// (<see cref="IGitMediationService.CheckAnswererAsync"/>), and any delivery the receiver
/// could not resolve to a tenant. An answer drives planning and code, so a drive-by comment on
/// a public repo must neither inject requirements nor burn the wait.</para>
///
/// <para><b>Tenant scoping.</b> Only the receiver-resolved tenant is forwarded (never anything
/// from the payload); the engine folds it into the bookmark name, so a reply resolved to tenant
/// A can never resume tenant B's wait.</para>
///
/// <para>A 404 from the engine is the normal case — most comments are not answers to a waiting
/// clarification. A redelivery that races the first meets a claimed bookmark (404).</para>
/// </summary>
public sealed class IssueReplyWebhookHandler : IWebhookHandler
{
    internal const string ElsaClientName = Ci.CiCompletionPollerService.ElsaClientName;
    internal const string ResumePath = "/elsa/api/adl/issue-reply/resume";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<IssueReplyWebhookHandler> _logger;

    public IssueReplyWebhookHandler(
        IHttpClientFactory httpClientFactory,
        IServiceScopeFactory scopeFactory,
        PlatformKind kind,
        string eventTypePattern,
        ILogger<IssueReplyWebhookHandler> logger)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(scopeFactory);
        _scopeFactory = scopeFactory;
        ArgumentException.ThrowIfNullOrWhiteSpace(eventTypePattern);
        ArgumentNullException.ThrowIfNull(logger);
        _httpClientFactory = httpClientFactory;
        Kind = kind;
        EventTypePattern = eventTypePattern;
        _logger = logger;
    }

    public PlatformKind Kind { get; }

    public string EventTypePattern { get; }

    /// <summary>A person's new comment on an issue.</summary>
    /// <param name="AuthorAssociation">GitHub's <c>author_association</c>; null elsewhere.</param>
    /// <param name="AuthoredIssue">Whether the commenter opened the issue (from the payload).</param>
    internal sealed record IssueReply(int IssueNumber, string Body, string? Author, string? AuthorAssociation, bool AuthoredIssue);

    public async Task HandleAsync(PlatformWebhookEvent evt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(evt);

        if (evt.TenantId is null)
        {
            _logger.LogDebug("{Kind} issue comment has no resolved tenant — not forwarded", Kind);
            return;
        }
        if (string.IsNullOrWhiteSpace(evt.RepoFullName)) return;
        if (!TryExtractReply(evt, out var reply)) return;

        if (FinalAcceptance.IsAuthorAccept(reply.Body) && !reply.AuthoredIssue) return;

        // Who may answer: the issue author, or write access and up — never Tamma itself.
        AnswererCheck check;
        using (var scope = _scopeFactory.CreateScope())
        {
            var git = scope.ServiceProvider.GetRequiredService<IGitMediationService>();
            check = await git.CheckAnswererAsync(
                evt.TenantId, evt.RepoFullName, reply.Author ?? "", reply.AuthorAssociation, reply.AuthoredIssue, ct)
                .ConfigureAwait(false);
        }
        if (check == AnswererCheck.LookupFailed)
        {
            _logger.LogWarning(
                "Ignored a comment on {Repo}#{Issue}: the permission lookup for the commenter failed, so it could not be "
                + "confirmed they may answer. The wait was not resumed; if it times out, a re-queue reads the replies "
                + "posted since the questions again (and repeats this check).",
                LogSanitizer.Clean(evt.RepoFullName), reply.IssueNumber);
            return;
        }
        if (check != AnswererCheck.Allowed)
        {
            _logger.LogInformation(
                "Ignored a comment on {Repo}#{Issue}: the commenter is not the issue author or someone with write access",
                LogSanitizer.Clean(evt.RepoFullName), reply.IssueNumber);
            return;
        }

        var engine = _httpClientFactory.CreateClient(ElsaClientName);
        using var response = await engine.PostAsJsonAsync(
            ResumePath,
            new
            {
                tenantId = evt.TenantId.Value.ToString(),
                repository = evt.RepoFullName,
                issueNumber = reply.IssueNumber,
                body = reply.Body,
                author = reply.Author,
                authoredIssue = reply.AuthoredIssue,
            },
            Json, ct).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogDebug("No clarification waiting on {Repo}#{Issue} — comment not forwarded",
                LogSanitizer.Clean(evt.RepoFullName), reply.IssueNumber);
            return;
        }
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Issue-reply resume for {Repo}#{Issue} returned {Status}; the clarification timeout remains the backstop",
                LogSanitizer.Clean(evt.RepoFullName), reply.IssueNumber, (int)response.StatusCode);
            return;
        }

        _logger.LogInformation("Resumed the clarification wait on {Repo}#{Issue} from an issue reply",
            LogSanitizer.Clean(evt.RepoFullName), reply.IssueNumber);
    }

    /// <summary>
    /// Read a person's new issue comment from the payload. False for Tamma's own comments,
    /// bots, PR/MR comments, edits, empty bodies or an unrecognised shape.
    /// </summary>
    internal static bool TryExtractReply(PlatformWebhookEvent evt, out IssueReply reply)
    {
        reply = default!;
        var root = evt.ParsedJson;
        if (root.ValueKind != JsonValueKind.Object) return false;

        int issueNumber;
        string? body;
        string? author;
        string? association = null;
        bool authoredIssue;
        switch (evt.Kind)
        {
            case PlatformKind.GitHub:
            case PlatformKind.Gitea:
            case PlatformKind.Forgejo:
            {
                var action = ReadString(root, "action");
                if (action is not null && !string.Equals(action, "created", StringComparison.OrdinalIgnoreCase)) return false;
                if (!root.TryGetProperty("issue", out var issue) || issue.ValueKind != JsonValueKind.Object) return false;
                // A PR conversation comment is an issue_comment too.
                if (issue.TryGetProperty("pull_request", out var pr) && pr.ValueKind == JsonValueKind.Object) return false;
                if (root.TryGetProperty("is_pull", out var isPull) && isPull.ValueKind == JsonValueKind.True) return false;
                if (!root.TryGetProperty("comment", out var comment) || comment.ValueKind != JsonValueKind.Object) return false;

                issueNumber = ReadInt(issue, "number") ?? 0;
                body = ReadString(comment, "body");
                comment.TryGetProperty("user", out var user);
                author = ReadString(user, "login");
                association = ReadString(comment, "author_association");
                issue.TryGetProperty("user", out var issueUser);
                authoredIssue = IssueReplyPolicy.IsIssueAuthor(author, ReadString(issueUser, "login"));
                if (IsBot(user) || (root.TryGetProperty("sender", out var sender) && IsBot(sender))) return false;
                break;
            }
            case PlatformKind.GitLab:
            {
                if (!root.TryGetProperty("object_attributes", out var attrs) || attrs.ValueKind != JsonValueKind.Object) return false;
                if (!string.Equals(ReadString(attrs, "noteable_type"), "Issue", StringComparison.Ordinal)) return false;
                var action = ReadString(attrs, "action");
                if (action is not null && !string.Equals(action, "create", StringComparison.OrdinalIgnoreCase)) return false;
                if (!root.TryGetProperty("issue", out var issue) || issue.ValueKind != JsonValueKind.Object) return false;

                issueNumber = ReadInt(issue, "iid") ?? 0;
                body = ReadString(attrs, "note");
                root.TryGetProperty("user", out var user);
                author = ReadString(user, "username");
                var userId = ReadInt(user, "id");
                authoredIssue = userId is > 0 && userId == ReadInt(issue, "author_id");
                if (user.ValueKind == JsonValueKind.Object
                    && user.TryGetProperty("bot", out var bot) && bot.ValueKind == JsonValueKind.True) return false;
                break;
            }
            default:
                return false;
        }

        if (issueNumber <= 0 || string.IsNullOrWhiteSpace(body) || string.IsNullOrWhiteSpace(author)) return false;
        if (TammaCommentMarker.IsMarked(body)) return false;
        if (!FinalAcceptance.IsAuthorAccept(body) && !IssueReplyPolicy.IsSubstantive(body)) return false;

        reply = new IssueReply(issueNumber, body!, author, association, authoredIssue);
        return true;
    }

    private static bool IsBot(JsonElement user)
    {
        if (user.ValueKind != JsonValueKind.Object) return false;
        if (string.Equals(ReadString(user, "type"), "Bot", StringComparison.OrdinalIgnoreCase)) return true;
        var login = ReadString(user, "login");
        return login is not null && login.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase);
    }

    private static int? ReadInt(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var p)) return null;
        return p.ValueKind switch
        {
            JsonValueKind.Number when p.TryGetInt32(out var n) => n,
            JsonValueKind.String when int.TryParse(p.GetString(), out var s) => s,
            _ => null,
        };
    }

    private static string? ReadString(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var p)) return null;
        return p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };
}
