namespace Tamma.Data;

public interface ITenantContext
{
    Guid? TenantId { get; }
    void SetTenantId(Guid tenantId);
    void ClearTenantId();
}

internal static class TenantContextExtensions
{
    public static Guid RequireMatchingTenant(this ITenantContext context, Guid? requestedTenantId)
    {
        if (context.TenantId is not Guid bound || bound == Guid.Empty || requestedTenantId != bound)
            throw new InvalidOperationException("The requested tenant must match the bound tenant.");
        return bound;
    }
}
