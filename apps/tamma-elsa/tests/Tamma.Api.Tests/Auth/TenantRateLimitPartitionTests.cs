using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using NUnit.Framework;
using Tamma.Api.Middleware;

namespace Tamma.Api.Tests.Auth;

/// <summary>
/// The agent-run re-run (which also lifts a tenant's provider refusal holds, tamma-desktop
/// #897) is limited per tenant, not in one window shared by every tenant: another tenant's
/// burst never answers a person's re-run with 429.
/// </summary>
[TestFixture]
public class TenantRateLimitPartitionTests
{
    private static HttpContext As(params Claim[] claims) =>
        new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };

    private static readonly string TenantA = Guid.NewGuid().ToString();
    private static readonly string TenantB = Guid.NewGuid().ToString();

    [TestCase("active_tenant_id")]
    [TestCase("tenantId")]
    [TestCase("tid")]
    public void A_tenant_claim_is_its_own_partition(string claim)
    {
        TenantRateLimitPartition.KeyFor(As(new Claim(claim, TenantA))).Should().Be("tenant:" + TenantA);
    }

    [Test]
    public void Two_tenants_never_share_a_window()
    {
        TenantRateLimitPartition.KeyFor(As(new Claim("active_tenant_id", TenantA)))
            .Should().NotBe(TenantRateLimitPartition.KeyFor(As(new Claim("active_tenant_id", TenantB))));
    }

    [Test]
    public void The_active_tenant_claim_wins_over_the_legacy_ones()
    {
        TenantRateLimitPartition.KeyFor(As(new Claim("tid", TenantB), new Claim("active_tenant_id", TenantA)))
            .Should().Be("tenant:" + TenantA);
    }

    [Test]
    public void With_no_tenant_the_user_is_the_partition()
    {
        TenantRateLimitPartition.KeyFor(As(new Claim(JwtRegisteredClaimNames.Sub, "user-7"))).Should().Be("user:user-7");
    }

    [Test]
    public void An_anonymous_request_shares_one_partition()
    {
        TenantRateLimitPartition.KeyFor(new DefaultHttpContext()).Should().Be("anonymous");
    }
}
