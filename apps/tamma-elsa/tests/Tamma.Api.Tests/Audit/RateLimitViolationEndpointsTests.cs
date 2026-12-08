using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using Tamma.Api.Authorization;
using Tamma.Api.Endpoints;
using Tamma.Core.Audit;
using Tamma.Data;
using Tamma.Data.Entities;

namespace Tamma.Api.Tests.Audit;

/// <summary>
/// Issue #439 — <see cref="RateLimitViolationEndpoints.GetTenantViolations"/>:
/// admin-only, counts <c>AUTH.APIKEY.RATE_LIMITED</c> per key for one tenant in
/// a window, never another tenant's rows or other event types.
/// </summary>
[TestFixture]
public class RateLimitViolationEndpointsTests
{
    private ControlPlaneDbContext _db = null!;
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
    private readonly TimeProvider _time = new FixedTime(Now);

    [SetUp]
    public void SetUp()
    {
        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(
                Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new ControlPlaneDbContext(options);
    }

    [TearDown]
    public void TearDown() => _db.Dispose();

    [TestCase(null)]
    [TestCase(TenantRoleHierarchy.Member)]
    public async Task NonAdmin_Gets403(string? role)
    {
        var result = await Invoke(Guid.NewGuid(), role);
        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Test]
    public async Task CountsPerKey_ForThisTenantAndWindowOnly()
    {
        var tenant = Guid.NewGuid();
        var other = Guid.NewGuid();
        var keyA = Guid.NewGuid();
        var keyB = Guid.NewGuid();

        Add(SensitiveActionCatalog.ApiKeyRateLimited, tenant, keyA, Now.AddHours(-1));
        Add(SensitiveActionCatalog.ApiKeyRateLimited, tenant, keyA, Now.AddHours(-2));
        Add(SensitiveActionCatalog.ApiKeyRateLimited, tenant, keyA, Now.AddMinutes(-5));
        Add(SensitiveActionCatalog.ApiKeyRateLimited, tenant, keyB, Now.AddHours(-3));
        // Outside the default 24h window.
        Add(SensitiveActionCatalog.ApiKeyRateLimited, tenant, keyB, Now.AddDays(-2));
        // Another tenant.
        Add(SensitiveActionCatalog.ApiKeyRateLimited, other, keyA, Now.AddHours(-1));
        // Another event type.
        Add(SensitiveActionCatalog.ApiKeyUsed, tenant, keyA, Now.AddHours(-1));
        await _db.SaveChangesAsync();

        var result = await Invoke(tenant, TenantRoleHierarchy.Admin);

        var body = result.Should().BeOfType<Ok<RateLimitViolationEndpoints.RateLimitViolationsResponse>>()
            .Subject.Value!;
        body.TenantId.Should().Be(tenant);
        body.Total.Should().Be(4);
        body.Truncated.Should().BeFalse();
        body.From.Should().Be(Now.AddHours(-24));
        body.To.Should().Be(Now);
        body.Keys.Should().HaveCount(2);
        body.Keys[0].ApiKeyId.Should().Be(keyA.ToString("D"));
        body.Keys[0].Count.Should().Be(3);
        body.Keys[0].ApiKeyPrefix.Should().Be("tamma_sk_u_a");
        body.Keys[0].LastSeenAt.Should().Be(Now.AddMinutes(-5));
        body.Keys[1].ApiKeyId.Should().Be(keyB.ToString("D"));
        body.Keys[1].Count.Should().Be(1);
    }

    [Test]
    public async Task ExplicitWindow_IsHonoured()
    {
        var tenant = Guid.NewGuid();
        var key = Guid.NewGuid();
        Add(SensitiveActionCatalog.ApiKeyRateLimited, tenant, key, Now.AddDays(-2));
        Add(SensitiveActionCatalog.ApiKeyRateLimited, tenant, key, Now.AddHours(-1));
        await _db.SaveChangesAsync();

        var result = await Invoke(tenant, TenantRoleHierarchy.Owner,
            from: Now.AddDays(-3), to: Now.AddDays(-1));

        var body = ((Ok<RateLimitViolationEndpoints.RateLimitViolationsResponse>)result).Value!;
        body.Total.Should().Be(1);
    }

    [Test]
    public async Task BadWindow_Gets400()
    {
        (await Invoke(Guid.NewGuid(), TenantRoleHierarchy.Admin, from: Now, to: Now.AddHours(-1)))
            .Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        (await Invoke(Guid.NewGuid(), TenantRoleHierarchy.Admin, from: Now.AddDays(-40), to: Now))
            .Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Test]
    public async Task SumsBlockedCount_AndGroupsMissingKeyIdAsUnknown()
    {
        var tenant = Guid.NewGuid();
        var key = Guid.NewGuid();
        Add(SensitiveActionCatalog.ApiKeyRateLimited, tenant, key, Now.AddHours(-1), blockedCount: "40");
        Add(SensitiveActionCatalog.ApiKeyRateLimited, tenant, key, Now.AddHours(-2), blockedCount: "2");
        _db.PlatformEvents.Add(new PlatformEvent
        {
            Id = Guid.NewGuid(),
            Type = SensitiveActionCatalog.ApiKeyRateLimited,
            TenantId = tenant,
            Tags = "{}",
            CreatedAt = Now.AddHours(-1),
        });
        await _db.SaveChangesAsync();

        var body = ((Ok<RateLimitViolationEndpoints.RateLimitViolationsResponse>)
            await Invoke(tenant, TenantRoleHierarchy.Admin)).Value!;

        body.Total.Should().Be(43);
        body.Keys[0].ApiKeyId.Should().Be(key.ToString("D"));
        body.Keys[0].Count.Should().Be(42);
        body.Keys[1].ApiKeyId.Should().Be("unknown");
        body.Keys[1].Count.Should().Be(1);
    }

    [Test]
    public async Task ToNearMinValue_Gets400()
    {
        (await Invoke(Guid.NewGuid(), TenantRoleHierarchy.Admin, to: DateTime.MinValue))
            .Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    private void Add(string type, Guid tenant, Guid key, DateTime at, string? blockedCount = null)
    {
        var tags = new Dictionary<string, string>
        {
            ["apiKeyId"] = key.ToString("D"),
            ["apiKeyPrefix"] = "tamma_sk_u_a",
        };
        if (blockedCount is not null) tags["blockedCount"] = blockedCount;
        _db.PlatformEvents.Add(new PlatformEvent
        {
            Id = Guid.NewGuid(),
            Type = type,
            TenantId = tenant,
            Tags = JsonSerializer.Serialize(tags),
            CreatedAt = at,
        });
    }

    private Task<IResult> Invoke(Guid tenant, string? role, DateTime? from = null, DateTime? to = null)
    {
        var ctx = new DefaultHttpContext();
        if (role is not null)
            ctx.Items[RequireTenantMembershipFilter.TenantRoleItemKey] = role;
        return RateLimitViolationEndpoints.GetTenantViolations(
            tenant, _db, ctx, _time, from, to, CancellationToken.None);
    }

    private sealed class FixedTime(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now);
    }
}
