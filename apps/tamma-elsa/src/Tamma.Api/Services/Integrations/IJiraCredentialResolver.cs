namespace Tamma.Api.Services.Integrations;

/// <summary>
/// Resolves only the verified tenant's JIRA bundle from the secret cabinet
/// (<c>integration/jira/config</c>, <c>Scope=tenant</c>). Missing tenant context,
/// absent bundles, and incomplete bundles return <c>null</c> so mediation returns
/// <c>JIRA_CREDENTIAL_UNAVAILABLE</c>. Local <c>Jira:*</c> configuration is never
/// consulted.
/// </summary>
public interface IJiraCredentialResolver
{
    /// <summary>
    /// Resolve the JIRA credential for <paramref name="tenantId"/>, or
    /// <c>null</c> when tenant context is missing or no complete tenant bundle exists.
    /// </summary>
    Task<JiraCredentialResolution?> ResolveAsync(
        Guid? tenantId, CancellationToken ct = default);

    /// <summary>
    /// Evict any cached resolution for <paramref name="tenantId"/> so the next
    /// resolve re-reads the cabinet. Called by the write endpoints after a
    /// set/remove mutation (mirrors the provider resolver's cache invalidation).
    /// </summary>
    void Invalidate(Guid? tenantId);
}
