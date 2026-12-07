using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.TenantLifecycle;
using Tamma.Data;
using Tamma.Data.Entities;

namespace Tamma.Api.Tests.TenantLifecycle;

/// <summary>
/// GDPR audit B5 — the control-plane events purge runs against the real
/// schema: it removes the tenant's platform_events except the TENANT.*
/// lifecycle trail, and leaves other tenants alone.
/// </summary>
[TestFixture]
public class PurgeTenantControlPlaneEventsTests
{
    [Test]
    public async Task PurgeAsync_DeletesTenantEvents_KeepsLifecycleTrail_AndOtherTenants()
    {
        await ApiTestFixture.ResetDatabaseAsync();
        using var scope = ApiTestFixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var tenant = Guid.NewGuid();
        var other = Guid.NewGuid();
        db.PlatformEvents.AddRange(
            new PlatformEvent { Type = "USER.LOGIN.SUCCESS", TenantId = tenant, Tags = """{"actorEmail":"a@example.com"}""" },
            new PlatformEvent { Type = "SECRET.REVEAL", TenantId = tenant },
            new PlatformEvent { Type = "TENANT.DELETE.REQUESTED", TenantId = tenant },
            new PlatformEvent { Type = "USER.LOGIN.SUCCESS", TenantId = other });
        await db.SaveChangesAsync();

        var deleted = await PurgeTenantControlPlaneEventsActivity.PurgeAsync(db, tenant, CancellationToken.None);

        deleted.Should().Be(2);
        (await db.PlatformEvents.Where(e => e.TenantId == tenant).Select(e => e.Type).ToListAsync())
            .Should().Equal("TENANT.DELETE.REQUESTED");
        (await db.PlatformEvents.CountAsync(e => e.TenantId == other)).Should().Be(1);
    }
}
