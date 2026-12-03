using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.ElsaServer.Endpoints;

namespace Tamma.Activities.Tests.Endpoints;

/// <summary>
/// The engine-side production-deploy approval resume seam
/// (<c>POST /elsa/api/adl/deploy-approval/resume</c>, completeness audit P0
/// item 3). Mirrors <see cref="MergeApprovalResumeEndpointTests"/>: it
///   - computes the SAME tenant+repo+SHA-scoped bookmark name as the gate activity;
///   - resolves only the matching (single) instance and resumes it;
///   - REFUSES with 409 on a multi-match (globally-unique name) rather than
///     resuming an arbitrary one;
///   - 404s when no bookmark matches (a cross-tenant/cross-SHA resume hits this).
/// </summary>
[TestFixture]
public class DeploymentApprovalResumeEndpointTests
{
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
        _runtime
            .Setup(r => r.CreateClientAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_client.Object);
        _client
            .Setup(c => c.RunInstanceAsync(It.IsAny<RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RunWorkflowInstanceResponse());
    }

    private static DeploymentApprovalResumeEndpoint.ResumeRequest Req(
        int issue, string decision, string? tenantId, string? repo, string? sha, string? stage = null)
        => new(issue, decision, Feedback: null, Approver: null, TenantId: tenantId, Repository: repo, MergeSha: sha, Stage: stage);

    private static StoredBookmark Bookmark(string name, string instanceId) => ResumableState.Register(NewBookmark(name, instanceId));

    private static StoredBookmark NewBookmark(string name, string instanceId)
        => new() { Name = name, WorkflowInstanceId = instanceId, Id = Guid.NewGuid().ToString() };

    private void SetupFind(string expectedName, params StoredBookmark[] matches) =>
        _bookmarks
            .Setup(b => b.FindManyAsync(
                It.Is<BookmarkFilter>(f => f.Name == expectedName), It.IsAny<CancellationToken>()))
            .ReturnsAsync(matches.AsEnumerable());

    [Test]
    public async Task Resume_UsesTenantRepoShaScopedBookmarkName_AndResumesMatch()
    {
        var tenant = Guid.NewGuid().ToString();
        var expected = WaitForDeploymentApprovalActivity.BookmarkName(tenant, "octo/repo", 42, "deadbeef");
        SetupFind(expected, Bookmark(expected, "wf-instance-1"));

        var result = await DeploymentApprovalResumeEndpoint.Resume(
            Req(42, "approve", tenant, "octo/repo", "deadbeef"),
            _bookmarks.Object, _runtime.Object, NullLoggerFactory.Instance, CancellationToken.None);

        StatusCodeOf(result).Should().Be(StatusCodes.Status200OK);
        _client.Verify(c => c.RunInstanceAsync(
            It.Is<RunWorkflowInstanceRequest>(r => (string)r.Input!["decision"] == "approve"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task Resume_CrossTenant_NoMatchingBookmark_Returns404_NeverResumes()
    {
        var callerTenant = Guid.NewGuid().ToString();
        var callerName = WaitForDeploymentApprovalActivity.BookmarkName(callerTenant, "victim/repo", 5, "sha");
        SetupFind(callerName /* zero matches */);

        var result = await DeploymentApprovalResumeEndpoint.Resume(
            Req(5, "approve", callerTenant, "victim/repo", "sha"),
            _bookmarks.Object, _runtime.Object, NullLoggerFactory.Instance, CancellationToken.None);

        StatusCodeOf(result).Should().Be(StatusCodes.Status404NotFound);
        _client.Verify(c => c.RunInstanceAsync(
            It.IsAny<RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()), Times.Never,
            "a cross-tenant miss must never resume any instance");
    }

    [Test]
    public async Task Resume_MoreThanOneMatch_Refuses409_DoesNotResumeArbitrary()
    {
        var tenant = Guid.NewGuid().ToString();
        var name = WaitForDeploymentApprovalActivity.BookmarkName(tenant, "octo/repo", 1, "sha");
        SetupFind(name, Bookmark(name, "wf-a"), Bookmark(name, "wf-b"));

        var result = await DeploymentApprovalResumeEndpoint.Resume(
            Req(1, "approve", tenant, "octo/repo", "sha"),
            _bookmarks.Object, _runtime.Object, NullLoggerFactory.Instance, CancellationToken.None);

        StatusCodeOf(result).Should().Be(StatusCodes.Status409Conflict);
        _client.Verify(c => c.RunInstanceAsync(
            It.IsAny<RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()), Times.Never,
            "an ambiguous bookmark must refuse, not resume an arbitrary instance");
    }

    [Test]
    public async Task Resume_EmptyDecision_Returns400()
    {
        var result = await DeploymentApprovalResumeEndpoint.Resume(
            Req(1, "  ", Guid.NewGuid().ToString(), "octo/repo", "sha"),
            _bookmarks.Object, _runtime.Object, NullLoggerFactory.Instance, CancellationToken.None);

        StatusCodeOf(result).Should().Be(StatusCodes.Status400BadRequest);
    }

    [Test]
    public async Task Resume_RejectDecision_ResumesWithRejectPayload()
    {
        var tenant = Guid.NewGuid().ToString();
        var expected = WaitForDeploymentApprovalActivity.BookmarkName(tenant, "octo/repo", 9, "sha");
        SetupFind(expected, Bookmark(expected, "wf-reject"));

        var result = await DeploymentApprovalResumeEndpoint.Resume(
            Req(9, "reject", tenant, "octo/repo", "sha"),
            _bookmarks.Object, _runtime.Object, NullLoggerFactory.Instance, CancellationToken.None);

        StatusCodeOf(result).Should().Be(StatusCodes.Status200OK);
        _client.Verify(c => c.RunInstanceAsync(
            It.Is<RunWorkflowInstanceRequest>(r => (string)r.Input!["decision"] == "reject"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task Resume_DevStage_OnlyMatchesDevBookmark_NeverResumesStaging()
    {
        var tenant = Guid.NewGuid().ToString();
        var devBookmark = WaitForDeploymentApprovalActivity.BookmarkName(tenant, "octo/repo", 42, "sha1", "dev");
        var stagingBookmark = WaitForDeploymentApprovalActivity.BookmarkName(tenant, "octo/repo", 42, "sha1", "staging");
        SetupFind(devBookmark, Bookmark(devBookmark, "wf-dev"));
        SetupFind(stagingBookmark /* none */);

        // Staging resume must 404 when only Dev is waiting.
        var stagingResult = await DeploymentApprovalResumeEndpoint.Resume(
            Req(42, "approve", tenant, "octo/repo", "sha1", stage: "staging"),
            _bookmarks.Object, _runtime.Object, NullLoggerFactory.Instance, CancellationToken.None);
        StatusCodeOf(stagingResult).Should().Be(StatusCodes.Status404NotFound);

        // Dev resume hits the Dev bookmark.
        var devResult = await DeploymentApprovalResumeEndpoint.Resume(
            Req(42, "approve", tenant, "octo/repo", "sha1", stage: "dev"),
            _bookmarks.Object, _runtime.Object, NullLoggerFactory.Instance, CancellationToken.None);
        StatusCodeOf(devResult).Should().Be(StatusCodes.Status200OK);
        _client.Verify(c => c.RunInstanceAsync(It.IsAny<RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task ResumeAndLocate_ReleaseTag_UseTheReleaseKey_NotTheIssueKey()
    {
        var tenant = Guid.NewGuid().ToString();
        var expected = WaitForDeploymentApprovalActivity.ReleaseBookmarkName(tenant, "octo/repo", "v1.4.0", "production");
        expected.Should().Contain("-octo_repo-release-v1.4.0-");
        SetupFind(expected, Bookmark(expected, "wf-release"));
        var req = new DeploymentApprovalResumeEndpoint.ResumeRequest(
            0, "approve", Feedback: null, Approver: "a@b.test", TenantId: tenant, Repository: "octo/repo",
            MergeSha: null, Stage: null, ReleaseTag: "v1.4.0");

        var locate = await DeploymentApprovalResumeEndpoint.Locate(
            req, _bookmarks.Object, NullLoggerFactory.Instance, CancellationToken.None);
        StatusCodeOf(locate).Should().Be(StatusCodes.Status200OK);

        var resume = await DeploymentApprovalResumeEndpoint.Resume(
            req, _bookmarks.Object, _runtime.Object, NullLoggerFactory.Instance, CancellationToken.None);
        StatusCodeOf(resume).Should().Be(StatusCodes.Status200OK);
        _client.Verify(c => c.RunInstanceAsync(It.IsAny<RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task Resume_ReleaseTag_ForARepoThatOnlyLooksAlike_Returns404()
    {
        // acme/pay_api is waiting; an approval for acme/pay-api (same normalized segment) must miss it.
        var tenant = Guid.NewGuid().ToString();
        var waiting = WaitForDeploymentApprovalActivity.ReleaseBookmarkName(tenant, "acme/pay_api", "v0.1.0", "production");
        SetupFind(waiting, Bookmark(waiting, "wf-other-repo"));
        _bookmarks
            .Setup(b => b.FindManyAsync(It.Is<BookmarkFilter>(f => f.Name != waiting), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<StoredBookmark>());

        var result = await DeploymentApprovalResumeEndpoint.Resume(
            new DeploymentApprovalResumeEndpoint.ResumeRequest(
                0, "approve", null, "a@b.test", tenant, "acme/pay-api", null, null, ReleaseTag: "v0.1.0"),
            _bookmarks.Object, _runtime.Object, NullLoggerFactory.Instance, CancellationToken.None);

        StatusCodeOf(result).Should().Be(StatusCodes.Status404NotFound);
        _client.Verify(c => c.RunInstanceAsync(It.IsAny<RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestCase("qa")]
    [TestCase("uat")]
    [TestCase("bogus")]
    public async Task ResumeAndLocate_ReservedOrInvalidStage_Returns400(string badStage)
    {
        var req = Req(1, "approve", Guid.NewGuid().ToString(), "octo/repo", "sha", stage: badStage);

        var resumeResult = await DeploymentApprovalResumeEndpoint.Resume(
            req, _bookmarks.Object, _runtime.Object, NullLoggerFactory.Instance, CancellationToken.None);
        StatusCodeOf(resumeResult).Should().Be(StatusCodes.Status400BadRequest);

        var locateResult = await DeploymentApprovalResumeEndpoint.Locate(
            req, _bookmarks.Object, NullLoggerFactory.Instance, CancellationToken.None);
        StatusCodeOf(locateResult).Should().Be(StatusCodes.Status400BadRequest);
    }

    private static int? StatusCodeOf(IResult result)
        => (result as IStatusCodeHttpResult)?.StatusCode;
}
