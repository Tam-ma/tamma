using Tamma.Activities.LlmCall.Credentials;
using Tamma.Activities.Security;
using Tamma.Api.Services.Secrets;
using Tamma.Api.Services.Secrets.Query;

namespace Tamma.Api.Services.Providers;

/// <summary>
/// Which model providers a tenant can call (port of Desktop #503: a document reviewer picks from
/// the tenant's set-up providers). A provider counts when it is allowed and enabled, and the tenant
/// has its own key for it or may use the platform's key.
/// </summary>
public interface ITenantProviderAvailability
{
    /// <summary>The tenant's usable providers, lower-case, in the allowlist's order of names.</summary>
    Task<IReadOnlyList<string>> ListUsableAsync(Guid tenantId, CancellationToken ct = default);
}

/// <summary>
/// Reads secret metadata only (never a key value) from the tenant's and the platform's cabinets.
/// A platform key supplied outside the cabinet (configuration) is not seen here, so a caller must
/// only add providers from this list, never drop a provider because it is missing from it.
/// </summary>
public sealed class TenantProviderAvailability : ITenantProviderAvailability
{
    private readonly ISecretQueryService _secrets;
    private readonly IPlatformFallbackPolicy _fallback;
    private readonly IProviderSettingsStore _settings;
    private readonly ProviderAllowlist _allowlist;

    public TenantProviderAvailability(
        ISecretQueryService secrets,
        IPlatformFallbackPolicy fallback,
        IProviderSettingsStore settings,
        ProviderAllowlist allowlist)
    {
        _secrets = secrets;
        _fallback = fallback;
        _settings = settings;
        _allowlist = allowlist;
    }

    public async Task<IReadOnlyList<string>> ListUsableAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty) return Array.Empty<string>();

        // A row with no active version is no key (the resolver treats it the same way).
        var own = (await _secrets.ListAsync(SecretScope.Tenant, tenantId, ct).ConfigureAwait(false))
            .Where(m => m.ActiveVersionNumber > 0)
            .Select(m => ProviderCabinetNames.TryParse(m.Name))
            .Where(p => p is not null)
            .Select(p => p!.ToLowerInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var platform = (await _secrets.ListAsync(SecretScope.Platform, null, ct).ConfigureAwait(false))
            .Where(m => m.ActiveVersionNumber > 0)
            .Select(m => m.Name)
            .ToHashSet(StringComparer.Ordinal);

        return _allowlist.GetAllowedProviders()
            .Select(p => p.ToLowerInvariant())
            .Distinct()
            .OrderBy(p => p, StringComparer.Ordinal)
            .Where(p => _settings.IsEnabled(p))
            .Where(p => own.Contains(p)
                        || (platform.Contains(ProviderCabinetNames.Platform(p)) && _fallback.IsPlatformFallbackAllowed(tenantId, p)))
            .ToList();
    }
}
