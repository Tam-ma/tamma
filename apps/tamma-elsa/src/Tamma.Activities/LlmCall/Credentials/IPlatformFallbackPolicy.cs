namespace Tamma.Activities.LlmCall.Credentials;

/// <summary>
/// Decides whether the platform-provided key may be used as a fallback when a
/// tenant has no BYOK key (Story 32-3 AC6.1). The plan-level / per-provider
/// gating that Epics 34/35 will drive plugs in here without changing the
/// resolver.
///
/// <para>Platform fallback is a tenant-call decision. Null or empty tenant
/// context is never eligible; explicit platform operations use
/// <see cref="IProviderCredentialResolver.ResolvePlatformAsync"/> instead.</para>
/// </summary>
public interface IPlatformFallbackPolicy
{
    /// <summary>
    /// True only when the platform key may be used for an identified tenant and
    /// provider. Null or empty tenant context always returns false.
    /// </summary>
    bool IsPlatformFallbackAllowed(Guid? tenantId, string providerName);
}
