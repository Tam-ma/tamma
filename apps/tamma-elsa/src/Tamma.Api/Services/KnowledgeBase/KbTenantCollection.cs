namespace Tamma.Api.Services.KnowledgeBase;

/// <summary>
/// The one vector collection a tenant may use. The API derives it from the
/// caller's verified tenant and ignores any collection name in the request,
/// so one tenant can never read, write or delete another tenant's embeddings.
/// </summary>
public static class KbTenantCollection
{
    public const string Prefix = "tenant_";

    public static string For(Guid tenantId)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("A tenant id is required.", nameof(tenantId));
        return Prefix + tenantId.ToString("N");
    }
}
