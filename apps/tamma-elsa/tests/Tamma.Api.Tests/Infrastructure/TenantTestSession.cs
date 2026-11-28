using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tamma.Api.Auth;
using Tamma.Api.Tests.Infrastructure;
using Tamma.Data;
using Tamma.Data.Entities;

namespace Tamma.Api.Tests;

internal static class TenantTestSession
{
    public static async Task EnsureTenantAsync(IServiceProvider root, Guid tenantId)
    {
        using var scope = root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var tenant = await db.Tenants.IgnoreQueryFilters().SingleOrDefaultAsync(t => t.Id == tenantId);
        if (tenant is null)
        {
            tenant = new Tenant { Id = tenantId, Name = "Test organization", Slug = $"test-{tenantId:N}", Type = "org" };
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync();
        }
        if (db.Entry(tenant).Property<byte[]?>("EncryptedConnectionString").CurrentValue is not { Length: > 0 })
        {
            await TestTenantProvisioning.ReseedPoolAsync(root, db.Database.GetConnectionString()!);
            await TestTenantProvisioning.ProvisionAsync(root, tenantId);
        }
    }

    public static async Task<string> TokenAsync(IServiceProvider root, Guid tenantId,
        string role = "owner", string platformRole = "user", Guid? userId = null)
    {
        await EnsureTenantAsync(root, tenantId);
        using var scope = root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var id = userId ?? Guid.NewGuid();
        var user = await db.Users.FindAsync(id);
        if (user is null)
        {
            user = new User { Id = id, Email = $"actor-{id:N}@example.test" };
            db.Users.Add(user);
        }
        user.PlatformRole = platformRole;
        var membership = await db.TenantMemberships.SingleOrDefaultAsync(m => m.TenantId == tenantId && m.UserId == id);
        if (membership is null)
            db.TenantMemberships.Add(new TenantMembership { TenantId = tenantId, UserId = id, Role = role });
        else
            membership.Role = role;
        await db.SaveChangesAsync();
        return scope.ServiceProvider.GetRequiredService<IJwtService>().GenerateAccessToken(user, tenantId, role);
    }
}
