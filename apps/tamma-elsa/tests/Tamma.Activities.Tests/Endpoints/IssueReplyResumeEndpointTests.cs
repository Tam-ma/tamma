using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.Documents;
using Tamma.ElsaServer.Endpoints;

namespace Tamma.Activities.Tests.Endpoints;

/// <summary>
/// The engine side of "answers posted on the issue resume the clarification wait". The
/// issue-comment webhook forwards a person's comment here; the endpoint finds the wait by its
/// tenant + repo + issue bookmark and resumes it with the comment as the answers.
/// </summary>
[TestFixture]
public class IssueReplyResumeEndpointTests
{
    private const string Repo = "acme/widgets";
    private Mock<IBookmarkStore> _bookmarks = null!;
    private Mock<IWorkflowRuntime> _runtime = null!;
    private Mock<IWorkflowClient> _client = null!;

    [SetUp]
    public void SetUp()
    {
        _bookmarks = new Mock<IBookmarkStore>();
        _runtime = new Mock<IWorkflowRuntime>();
        _client = new Mock<IWorkflowClient>();
        ResumableState.Arrange(_client);
        _runtime.Setup(r => r.CreateClientAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_client.Object);
        _client.Setup(c => c.RunInstanceAsync(It.IsAny<RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RunWorkflowInstanceResponse());
        _bookmarks.Setup(b => b.DeleteAsync(It.IsAny<BookmarkFilter>(), It.IsAny<CancellationToken>())).ReturnsAsync(1);
    }

    private static IssueReplyResumeEndpoint.ResumeRequest Req(string? tenant, int issue = 42, string body = "web app, OAuth2", string? author = "alice")
        => new(tenant, Repo, issue, body, author);

    private static StoredBookmark Bookmark(string name, string instanceId)
        => ResumableState.Register(new StoredBookmark { Name = name, WorkflowInstanceId = instanceId, Id = Guid.NewGuid().ToString() });

    private void SetupFind(string name, params StoredBookmark[] matches) =>
        _bookmarks.Setup(b => b.FindManyAsync(It.Is<BookmarkFilter>(f => f.Name == name), It.IsAny<CancellationToken>()))
            .ReturnsAsync(matches.AsEnumerable());

    private Task<IResult> Invoke(IssueReplyResumeEndpoint.ResumeRequest req)
        => IssueReplyResumeEndpoint.Resume(req, _bookmarks.Object, _runtime.Object, NullLoggerFactory.Instance, CancellationToken.None);

    private static int? Status(IResult r) => (r as IStatusCodeHttpResult)?.StatusCode;

    [Test]
    public void Bookmark_name_folds_tenant_repo_and_issue()
    {
        WaitForDocumentInputActivity.IssueReplyBookmarkName("T-1", "Acme/Widgets", 42)
            .Should().Be(LifecycleBookmarks.ForIssueReply("T-1", "Acme/Widgets", 42))
            .And.Be("issue-reply-t_2d1-acme_2fwidgets-42");
        LifecycleBookmarks.ForIssueReply("tenant-a", Repo, 42)
            .Should().NotBe(LifecycleBookmarks.ForIssueReply("tenant-b", Repo, 42));
    }

    [TestCase("org/my-repo", "org/my_repo")]
    [TestCase("org/my-repo", "org/my.repo")]
    [TestCase("org-a/b", "org/a-b")]
    [TestCase("org/a_2d", "org/a-")]
    public void Different_repos_never_share_a_bookmark_name(string a, string b)
    {
        LifecycleBookmarks.ForIssueReply("t", a, 5).Should().NotBe(LifecycleBookmarks.ForIssueReply("t", b, 5),
            "a reply on one repo must never resume another repo's wait");
    }

    [Test]
    public void Repo_case_does_not_matter_because_the_platforms_ignore_it()
    {
        LifecycleBookmarks.ForIssueReply("t", "Acme/Widgets", 5).Should().Be(LifecycleBookmarks.ForIssueReply("t", "acme/widgets", 5));
    }

    [Test]
    public async Task A_reply_resumes_the_wait_with_the_comment_as_the_answers()
    {
        var tenant = Guid.NewGuid().ToString();
        var name = LifecycleBookmarks.ForIssueReply(tenant, Repo, 42);
        var bookmark = Bookmark(name, "wf-clarify");
        SetupFind(name, bookmark);

        var result = await Invoke(Req(tenant));

        Status(result).Should().Be(StatusCodes.Status200OK);
        _bookmarks.Verify(b => b.DeleteAsync(It.Is<BookmarkFilter>(f => f.BookmarkId == bookmark.Id), It.IsAny<CancellationToken>()), Times.Once,
            "the bookmark is claimed before running, so a redelivery cannot resume twice");
        _client.Verify(c => c.RunInstanceAsync(
            It.Is<RunWorkflowInstanceRequest>(r =>
                r.BookmarkId == bookmark.Id
                && (bool)r.Input!["Received"]
                && ((string)r.Input!["InputJson"]).Contains("web app, OAuth2")
                && ((string)r.Input!["InputJson"]).Contains("alice")),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task OnlyTheIssueAuthorCanClaimAnAcceptanceWait()
    {
        var tenant = Guid.NewGuid().ToString();
        var name = LifecycleBookmarks.ForIssueAcceptance(tenant, Repo, 42);
        var bookmark = Bookmark(name, "wf-acceptance");
        SetupFind(name, bookmark);
        var request = Req(tenant, body: "/tamma accept");

        Status(await Invoke(request)).Should().Be(StatusCodes.Status403Forbidden);
        _bookmarks.Verify(b => b.DeleteAsync(It.IsAny<BookmarkFilter>(), It.IsAny<CancellationToken>()), Times.Never);
        Status(await Invoke(request with { AuthoredIssue = true })).Should().Be(StatusCodes.Status200OK);
        _client.Verify(c => c.RunInstanceAsync(
            It.Is<RunWorkflowInstanceRequest>(r => r.BookmarkId == bookmark.Id && (string)r.Input!["InputJson"] == "/tamma accept"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task Another_tenants_reply_never_resolves_the_wait()
    {
        var victim = Guid.NewGuid().ToString();
        var attacker = Guid.NewGuid().ToString();
        SetupFind(LifecycleBookmarks.ForIssueReply(victim, Repo, 42), Bookmark(LifecycleBookmarks.ForIssueReply(victim, Repo, 42), "wf-victim"));
        SetupFind(LifecycleBookmarks.ForIssueReply(attacker, Repo, 42));

        var result = await Invoke(Req(attacker));

        Status(result).Should().Be(StatusCodes.Status404NotFound);
        _client.Verify(c => c.RunInstanceAsync(It.IsAny<RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task No_waiting_clarification_is_a_404()
    {
        var tenant = Guid.NewGuid().ToString();
        SetupFind(LifecycleBookmarks.ForIssueReply(tenant, Repo, 42));
        Status(await Invoke(Req(tenant))).Should().Be(StatusCodes.Status404NotFound);
    }

    [Test]
    public async Task Two_waits_on_one_issue_refuse_with_409()
    {
        var tenant = Guid.NewGuid().ToString();
        var name = LifecycleBookmarks.ForIssueReply(tenant, Repo, 42);
        SetupFind(name, Bookmark(name, "wf-1"), Bookmark(name, "wf-2"));

        Status(await Invoke(Req(tenant))).Should().Be(StatusCodes.Status409Conflict);
        _client.Verify(c => c.RunInstanceAsync(It.IsAny<RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task A_concurrent_claim_loser_does_not_run()
    {
        var tenant = Guid.NewGuid().ToString();
        var name = LifecycleBookmarks.ForIssueReply(tenant, Repo, 42);
        SetupFind(name, Bookmark(name, "wf-1"));
        _bookmarks.Setup(b => b.DeleteAsync(It.IsAny<BookmarkFilter>(), It.IsAny<CancellationToken>())).ReturnsAsync(0);

        Status(await Invoke(Req(tenant))).Should().Be(StatusCodes.Status404NotFound);
        _client.Verify(c => c.RunInstanceAsync(It.IsAny<RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestCase(null, 42, "answer")]
    [TestCase("", 42, "answer")]
    [TestCase("t", 0, "answer")]
    [TestCase("t", 42, "  ")]
    public async Task Missing_tenant_issue_or_body_is_a_400(string? tenant, int issue, string body)
    {
        Status(await Invoke(Req(tenant, issue, body))).Should().Be(StatusCodes.Status400BadRequest);
        _bookmarks.Verify(b => b.FindManyAsync(It.IsAny<BookmarkFilter>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
