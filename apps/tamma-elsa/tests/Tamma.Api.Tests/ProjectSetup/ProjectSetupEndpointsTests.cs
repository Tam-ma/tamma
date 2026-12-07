using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Moq;
using NUnit.Framework;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.Git;
using Tamma.Api.Services.ProjectSetup;
using Tamma.Data;

namespace Tamma.Api.Tests.ProjectSetup;

[TestFixture]
public class ProjectSetupEndpointsTests
{
    [Test]
    public async Task Start_refuses_a_repository_the_tenant_cannot_reach_before_dispatching()
    {
        var tenant = new Mock<ITenantContext>();
        tenant.Setup(t => t.TenantId).Returns(Guid.NewGuid());
        var authorizer = new Mock<IGitRepoAuthorizer>();
        authorizer.Setup(a => a.AuthorizeAsync(It.IsAny<Guid?>(), "other/repo", It.IsAny<CancellationToken>()))
            .ReturnsAsync(GitRepoAuthorization.Deny("not this tenant's repository"));
        var http = new Mock<IHttpClientFactory>(MockBehavior.Strict); // any engine call fails the test

        var result = await ProjectSetupEndpoints.Start(
            new ProjectSetupEndpoints.StartRequest("other/repo"), tenant.Object, authorizer.Object, http.Object, CancellationToken.None);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        http.Verify(h => h.CreateClient(It.IsAny<string>()), Times.Never);
    }

    [Test]
    public void A_setup_branch_with_no_open_pr_is_a_conflict()
    {
        ProjectSetupEndpoints.StatusFor(ProjectSetupFailureCodes.SetupBranchExists).Should().Be(StatusCodes.Status409Conflict);
    }
}
