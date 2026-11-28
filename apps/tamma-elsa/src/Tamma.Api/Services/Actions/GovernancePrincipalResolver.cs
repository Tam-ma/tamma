using System.Security.Claims;
using Tamma.Api.Auth;
using Tamma.Api.Services.PromptStore;
using Tamma.Core.Actions;
using Tamma.Data;

namespace Tamma.Api.Services.Actions;

/// <summary>
/// Resolve policy ownership from the authenticated tenant context.
/// </summary>
public interface IGovernancePrincipalResolver
{
    /// <summary>Resolve the governance principal for the current plane.
    /// <paramref name="caller"/> is the authenticated request principal when
    /// one exists; null on engine/background planes.</summary>
    Task<GovernancePrincipal> ResolveAsync(
        ClaimsPrincipal? caller = null, CancellationToken ct = default);
}

/// <inheritdoc />
public sealed class GovernancePrincipalResolver : IGovernancePrincipalResolver
{
    private readonly ITenantContext _tenantContext;
    private readonly ActionGateEventsService? _events;
    private readonly ILogger<GovernancePrincipalResolver>? _logger;

    public GovernancePrincipalResolver(
        ITenantContext tenantContext,
        ActionGateEventsService? events = null,
        ILogger<GovernancePrincipalResolver>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(tenantContext);

        _tenantContext = tenantContext;
        _events = events;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<GovernancePrincipal> ResolveAsync(
        ClaimsPrincipal? caller = null, CancellationToken ct = default)
    {
        if (_tenantContext.TenantId is Guid tenantId && tenantId != Guid.Empty)
        {
            return GovernancePrincipal.ForTenant(tenantId);
        }

        // Platform scope ONLY — never a user row in SaaS (AC7/D9).
        _logger?.LogWarning(
            "Governance principal unresolved: SaaS request with no ambient tenant; "
            + "resolving against the platform scope only.");
        if (_events is not null)
        {
            await _events.EmitPrincipalUnresolvedAsync(
                "SaaS request with no ambient tenant context").ConfigureAwait(false);
        }
        return GovernancePrincipal.Platform;
    }
}
