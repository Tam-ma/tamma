using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Moq;
using NUnit.Framework;
using Tamma.Api.Authorization;
using Tamma.Api.Dtos.Orgs;
using Tamma.Api.Endpoints;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Orgs;

/// <summary>
/// <c>PUT /api/v1/orgs/{tenantId}/settings</c> must not let a tenant admin or
/// owner change the plan — billing sets it. Only a platform owner may.
/// </summary>
[TestFixture]
public class OrgSettingsPlanGuardTests
{
    private Mock<ITenantRepository> _tenantRepo = null!;
    private Mock<IAuthorizationService> _authorization = null!;
    private Tenant _tenant = null!;

    [SetUp]
    public void SetUp()
    {
        _tenant = new Tenant { Id = Guid.NewGuid(), Name = "Acme", Slug = "acme", Type = "org", Plan = "free" };
        _tenantRepo = new Mock<ITenantRepository>();
        _tenantRepo.Setup(r => r.GetByIdAsync(_tenant.Id)).ReturnsAsync(_tenant);
        _tenantRepo.Setup(r => r.UpdateAsync(It.IsAny<Tenant>())).ReturnsAsync((Tenant t) => t);
        _authorization = new Mock<IAuthorizationService>();
        SetPlatformOwner(false);
    }

    private void SetPlatformOwner(bool isPlatformOwner) =>
        _authorization
            .Setup(a => a.AuthorizeAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<object?>(), "PlatformOwnerAccess"))
            .ReturnsAsync(isPlatformOwner ? AuthorizationResult.Success() : AuthorizationResult.Failed());

    private Task<IResult> Put(string role, UpdateOrgSettingsRequest req)
    {
        var ctx = new DefaultHttpContext();
        ctx.Items[RequireTenantMembershipFilter.TenantRoleItemKey] = role;
        return OrgEndpoints.UpdateOrgSettings(_tenant.Id, req, _tenantRepo.Object, ctx, _authorization.Object);
    }

    [TestCase("admin")]
    [TestCase("owner")]
    public async Task PlanChange_ByTenantAdminOrOwner_Returns400_AndSavesNothing(string role)
    {
        var result = await Put(role, new UpdateOrgSettingsRequest("New Name", "enterprise", null));

        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        _tenant.Plan.Should().Be("free");
        _tenant.Name.Should().Be("Acme");
        _tenantRepo.Verify(r => r.UpdateAsync(It.IsAny<Tenant>()), Times.Never);
    }

    [Test]
    public async Task PlanChange_ByPlatformOwner_IsApplied()
    {
        SetPlatformOwner(true);

        var result = await Put("owner", new UpdateOrgSettingsRequest(null, "pro", null));

        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(StatusCodes.Status200OK);
        _tenant.Plan.Should().Be("pro");
    }

    [Test]
    public async Task NameChange_ByTenantAdmin_StillWorks()
    {
        var result = await Put("admin", new UpdateOrgSettingsRequest("New Name", null, null));

        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(StatusCodes.Status200OK);
        _tenant.Name.Should().Be("New Name");
        _tenant.Plan.Should().Be("free");
    }
}
