namespace Tamma.Api.Services.Integrations;

/// <summary>
/// Resolves only the verified tenant's email transport bundle from the secret
/// cabinet (<c>integration/email/config</c>, <c>Scope=tenant</c>). Missing tenant
/// context, absent bundles, and incomplete bundles return <c>null</c> so mediation
/// returns <c>EMAIL_CREDENTIAL_UNAVAILABLE</c>. Local <c>Email:*</c> configuration
/// is never consulted.
/// </summary>
public interface IEmailCredentialResolver
{
    /// <summary>
    /// Resolve the email transport credential for <paramref name="tenantId"/>, or
    /// <c>null</c> when tenant context is missing or no complete tenant bundle exists.
    /// </summary>
    Task<EmailCredentialResolution?> ResolveAsync(
        Guid? tenantId, CancellationToken ct = default);

    /// <summary>
    /// Evict any cached resolution for <paramref name="tenantId"/> so the next
    /// resolve re-reads the cabinet. Called by the write endpoints after a
    /// set/remove mutation.
    /// </summary>
    void Invalidate(Guid? tenantId);
}
