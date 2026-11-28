namespace Tamma.Activities.Core;

public static class TenantRunScope
{
    public static Guid Require(string? raw)
    {
        if (!Guid.TryParse(raw, out var tenantId) || tenantId == Guid.Empty)
            throw new InvalidOperationException("A verified, non-empty tenantId is required for this workflow run.");
        return tenantId;
    }
}
