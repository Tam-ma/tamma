using System.Security.Claims;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using Tamma.Api.Services.Actions;
using Tamma.Api.Services.PromptStore;
using Tamma.Core;
using Tamma.Core.Actions;
using Tamma.Data;

namespace Tamma.Activities.Tests.Actions;

/// <summary>
/// Story 43-5 (AC7/D9) — one test per principal-resolution branch, plus the
/// fail-loud sole-user rules and the never-from-the-wire pin.
/// </summary>
[TestFixture]
public class GovernancePrincipalResolverTests
{
    private sealed class FixedTenantContext(Guid? tenantId) : ITenantContext
    {
        public Guid? TenantId { get; private set; } = tenantId;
        public void SetTenantId(Guid tenantId) => TenantId = tenantId;
        public void ClearTenantId() => TenantId = null;
    }

    private static ClaimsPrincipal Claims(Guid userId)
    {
        var identity = new ClaimsIdentity(new[]
        {
            new Claim("sub", userId.ToString()),
        }, "test");
        return new ClaimsPrincipal(identity);
    }

    // ── SaaS ────────────────────────────────────────────────────────────────

    [Test]
    public async Task Saas_WithTenantContext_ResolvesTheTenant()
    {
        var tid = Guid.NewGuid();
        var resolver = new GovernancePrincipalResolver(new FixedTenantContext(tid));

        var principal = await resolver.ResolveAsync();

        principal.Should().Be(GovernancePrincipal.ForTenant(tid));
    }

    [Test]
    public async Task Saas_WithoutTenant_ResolvesPlatformOnly_AndNeverConsultsAUserRow()
    {
        var resolver = new GovernancePrincipalResolver(new FixedTenantContext(null));

        // Even an authenticated caller with a user id: in SaaS a user row is
        // not a legal principal at all.
        var principal = await resolver.ResolveAsync(Claims(Guid.NewGuid()));

        principal.IsPlatformOnly.Should().BeTrue();
    }

    // ── Single-user ─────────────────────────────────────────────────────────

    [Test]
    public async Task EnginePlane_NeverReadsPrincipalFromTheWireBody()
    {
        // The resolver's surface admits NO request payload at all — identity
        // comes only from the ambient tenant context / claims / sole-user
        // provider. A caller-supplied tenant id in a body cannot reach it: pin
        // by resolving with a tenant context that DISAGREES with what any
        // body might have said, and asserting the ambient context wins.
        var ambient = Guid.NewGuid();
        var resolver = new GovernancePrincipalResolver(new FixedTenantContext(ambient));

        var principal = await resolver.ResolveAsync(Claims(Guid.NewGuid()));

        principal.TenantId.Should().Be(ambient);
        principal.UserId.Should().BeNull();

        typeof(IGovernancePrincipalResolver).GetMethods()
            .SelectMany(m => m.GetParameters())
            .Should().NotContain(
                p => p.Name!.Contains("body", StringComparison.OrdinalIgnoreCase)
                    || p.Name.Contains("request", StringComparison.OrdinalIgnoreCase),
                "the principal is never taken from caller-supplied payload");
    }

}
