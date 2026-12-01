using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.Webhooks.Handlers;
using Tamma.Core.Requirements;
using Tamma.Platforms.Abstractions;

namespace Tamma.Api.Tests.Webhooks;

/// <summary>
/// Answers posted on the issue resume the clarification wait. The handler forwards a person's
/// new issue comment to the engine's issue-reply resume route with the receiver-resolved tenant;
/// it ignores Tamma's own comments, bot accounts, PR comments, edits and tenant-less deliveries.
/// </summary>
[TestFixture]
public class IssueReplyWebhookHandlerTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private RecordingHandler _engine = null!;

    [SetUp]
    public void SetUp() => _engine = new RecordingHandler();

    [TearDown]
    public void TearDown() => _engine.Dispose();

    private IssueReplyWebhookHandler Build(PlatformKind kind, string pattern)
    {
        var httpFactory = new Mock<IHttpClientFactory>();
        httpFactory.Setup(f => f.CreateClient(IssueReplyWebhookHandler.ElsaClientName))
            .Returns(() => new HttpClient(_engine) { BaseAddress = new Uri("http://engine.test") });
        return new IssueReplyWebhookHandler(httpFactory.Object, kind, pattern, NullLogger<IssueReplyWebhookHandler>.Instance);
    }

    private static PlatformWebhookEvent Event(PlatformKind kind, string eventType, string? action, string body, Guid? tenant, string? repo)
    {
        using var doc = JsonDocument.Parse(body);
        return new PlatformWebhookEvent(kind, eventType, action, WebhookEventCategory.Issue, Guid.NewGuid().ToString(),
            "42", repo, tenant, null, Encoding.UTF8.GetBytes(body), doc.RootElement.Clone());
    }

    private static string GitHubComment(string body, string login = "alice", string userType = "User", bool onPr = false, string action = "created")
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["action"] = action,
            ["issue"] = onPr
                ? new Dictionary<string, object?> { ["number"] = 42, ["pull_request"] = new { url = "x" } }
                : new Dictionary<string, object?> { ["number"] = 42 },
            ["comment"] = new { body, user = new { login, type = userType } },
            ["sender"] = new { login, type = userType },
            ["repository"] = new { full_name = "acme/widgets" },
        });

    [Test]
    public async Task A_persons_comment_on_the_issue_resumes_the_wait_with_the_receiver_tenant()
    {
        var handler = Build(PlatformKind.GitHub, "issue_comment.created");
        await handler.HandleAsync(Event(PlatformKind.GitHub, "issue_comment", "created",
            GitHubComment("It is a web app using OAuth2."), Tenant, "acme/widgets"));

        var post = _engine.Posts.Should().ContainSingle().Subject;
        post.Path.Should().Be(IssueReplyWebhookHandler.ResumePath);
        var body = JsonDocument.Parse(post.Body).RootElement;
        body.GetProperty("tenantId").GetString().Should().Be(Tenant.ToString());
        body.GetProperty("repository").GetString().Should().Be("acme/widgets");
        body.GetProperty("issueNumber").GetInt32().Should().Be(42);
        body.GetProperty("body").GetString().Should().Be("It is a web app using OAuth2.");
        body.GetProperty("author").GetString().Should().Be("alice");
    }

    [Test]
    public async Task Tammas_own_comment_is_ignored()
    {
        var handler = Build(PlatformKind.GitHub, "issue_comment.created");
        await handler.HandleAsync(Event(PlatformKind.GitHub, "issue_comment", "created",
            GitHubComment(TammaCommentMarker.Append("**Tamma: Clarifying Questions** ..."), login: "some-user"), Tenant, "acme/widgets"));
        _engine.Posts.Should().BeEmpty();
    }

    [TestCase("tamma-app[bot]", "Bot")]
    [TestCase("tamma-app[bot]", "User")]
    [TestCase("renovate", "Bot")]
    public async Task Bot_accounts_are_ignored(string login, string type)
    {
        var handler = Build(PlatformKind.GitHub, "issue_comment.created");
        await handler.HandleAsync(Event(PlatformKind.GitHub, "issue_comment", "created",
            GitHubComment("Tamma is processing this issue.", login, type), Tenant, "acme/widgets"));
        _engine.Posts.Should().BeEmpty();
    }

    [Test]
    public async Task A_comment_on_a_pull_request_is_ignored()
    {
        var handler = Build(PlatformKind.GitHub, "issue_comment.created");
        await handler.HandleAsync(Event(PlatformKind.GitHub, "issue_comment", "created",
            GitHubComment("lgtm", onPr: true), Tenant, "acme/widgets"));
        _engine.Posts.Should().BeEmpty();
    }

    [Test]
    public async Task A_delivery_with_no_resolved_tenant_is_ignored()
    {
        var handler = Build(PlatformKind.GitHub, "issue_comment.created");
        await handler.HandleAsync(Event(PlatformKind.GitHub, "issue_comment", "created",
            GitHubComment("answer"), tenant: null, "acme/widgets"));
        _engine.Posts.Should().BeEmpty("the wait is tenant-scoped; a guessed tenant could resume someone else's");
    }

    [Test]
    public async Task An_empty_comment_is_ignored()
    {
        var handler = Build(PlatformKind.GitHub, "issue_comment.created");
        await handler.HandleAsync(Event(PlatformKind.GitHub, "issue_comment", "created",
            GitHubComment("   "), Tenant, "acme/widgets"));
        _engine.Posts.Should().BeEmpty();
    }

    [Test]
    public async Task No_waiting_clarification_is_a_benign_404()
    {
        _engine.PostStatus = HttpStatusCode.NotFound;
        var handler = Build(PlatformKind.GitHub, "issue_comment.created");
        await handler.Invoking(h => h.HandleAsync(Event(PlatformKind.GitHub, "issue_comment", "created",
            GitHubComment("unrelated chatter"), Tenant, "acme/widgets"))).Should().NotThrowAsync();
    }

    [Test]
    public async Task Gitea_issue_comment_resumes_the_wait()
    {
        var handler = Build(PlatformKind.Gitea, "issue_comment.created");
        await handler.HandleAsync(Event(PlatformKind.Gitea, "issue_comment", "created",
            """
            { "action": "created", "is_pull": false, "issue": { "number": 9 },
              "comment": { "body": "mobile first", "user": { "login": "bob" } },
              "repository": { "full_name": "acme/forge" } }
            """, Tenant, "acme/forge"));

        var body = JsonDocument.Parse(_engine.Posts.Single().Body).RootElement;
        body.GetProperty("issueNumber").GetInt32().Should().Be(9);
        body.GetProperty("author").GetString().Should().Be("bob");
    }

    [Test]
    public async Task Gitea_pull_request_comment_is_ignored()
    {
        var handler = Build(PlatformKind.Gitea, "issue_comment.created");
        await handler.HandleAsync(Event(PlatformKind.Gitea, "issue_comment", "created",
            """
            { "action": "created", "is_pull": true, "issue": { "number": 9 },
              "comment": { "body": "lgtm", "user": { "login": "bob" } },
              "repository": { "full_name": "acme/forge" } }
            """, Tenant, "acme/forge"));
        _engine.Posts.Should().BeEmpty();
    }

    [Test]
    public async Task GitLab_note_on_an_issue_resumes_the_wait_with_the_issue_iid()
    {
        var handler = Build(PlatformKind.GitLab, "note");
        await handler.HandleAsync(Event(PlatformKind.GitLab, "note", null,
            """
            { "object_kind": "note", "user": { "username": "carol" },
              "object_attributes": { "noteable_type": "Issue", "note": "use SSO" },
              "issue": { "iid": 5 },
              "project": { "path_with_namespace": "group/app" } }
            """, Tenant, "group/app"));

        var body = JsonDocument.Parse(_engine.Posts.Single().Body).RootElement;
        body.GetProperty("issueNumber").GetInt32().Should().Be(5, "GitLab's issue number is the iid");
        body.GetProperty("body").GetString().Should().Be("use SSO");
        body.GetProperty("author").GetString().Should().Be("carol");
    }

    [Test]
    public async Task GitLab_note_on_a_merge_request_or_by_a_bot_is_ignored()
    {
        var handler = Build(PlatformKind.GitLab, "note");
        await handler.HandleAsync(Event(PlatformKind.GitLab, "note", null,
            """
            { "user": { "username": "carol" }, "object_attributes": { "noteable_type": "MergeRequest", "note": "x" },
              "merge_request": { "iid": 5 }, "project": { "path_with_namespace": "group/app" } }
            """, Tenant, "group/app"));
        await handler.HandleAsync(Event(PlatformKind.GitLab, "note", null,
            """
            { "user": { "username": "project_1_bot_abc", "bot": true }, "object_attributes": { "noteable_type": "Issue", "note": "x" },
              "issue": { "iid": 5 }, "project": { "path_with_namespace": "group/app" } }
            """, Tenant, "group/app"));
        _engine.Posts.Should().BeEmpty();
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public HttpStatusCode PostStatus { get; set; } = HttpStatusCode.OK;
        public List<(string Path, string Body)> Posts { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Posts.Add((request.RequestUri!.AbsolutePath, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(PostStatus) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        }
    }
}
