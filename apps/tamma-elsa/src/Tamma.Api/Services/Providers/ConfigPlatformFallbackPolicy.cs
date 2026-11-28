using Microsoft.Extensions.Configuration;
using Tamma.Activities.LlmCall.Credentials;
using Tamma.Api.Services.PromptStore;

namespace Tamma.Api.Services.Providers;

/// <summary>
/// v1 <see cref="IPlatformFallbackPolicy"/> (Story 32-3 AC6.1).
///
/// <para>Tenant calls may use platform credentials unless explicitly disabled by
/// <c>Providers:PlatformFallbackDisabled</c> globally or
/// <c>Providers:&lt;provider&gt;:PlatformFallbackDisabled</c> for one provider.
/// Null or empty tenant context is always denied. Explicit platform operations do
/// not use this tenant fallback policy.</para>
///
/// <para>The plan-level / per-provider gating that Epics 34/35 will drive plugs
/// in here without changing the resolver.</para>
/// </summary>
public sealed class ConfigPlatformFallbackPolicy : IPlatformFallbackPolicy
{
    private readonly IConfiguration _configuration;

    public ConfigPlatformFallbackPolicy(
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        _configuration = configuration;
    }

    /// <inheritdoc />
    public bool IsPlatformFallbackAllowed(Guid? tenantId, string providerName)
    {
        if (tenantId is not Guid tid || tid == Guid.Empty)
        {
            return false;
        }

        var provider = providerName.Trim().ToLowerInvariant();

        if (ReadBool($"Providers:{provider}:PlatformFallbackDisabled"))
        {
            return false;
        }

        if (ReadBool("Providers:PlatformFallbackDisabled"))
        {
            return false;
        }

        return true;
    }

    private bool ReadBool(string key)
    {
        var raw = _configuration[key];
        return !string.IsNullOrWhiteSpace(raw)
            && bool.TryParse(raw, out var v) && v;
    }
}
