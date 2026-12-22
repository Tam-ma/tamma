using Microsoft.AspNetCore.Http;
using Tamma.Api.Services.Agents;
using Tamma.Api.Services.Conventions;
using Tamma.Api.Services.PromptStore.Published;

namespace Tamma.Api.Endpoints;

/// <summary>
/// <c>(role, action)</c> checks at the HTTP boundary: <see cref="TryParsePair"/> for
/// <see cref="ConventionStoreEndpoints"/>, <see cref="TryParsePrompt"/> for
/// <see cref="PromptEndpoints"/>.
///
/// <para>
/// Validates two things:
/// <list type="number">
///   <item>The token strings are recognised by
///     <see cref="AgentRoleExtensions.Parse"/> /
///     <see cref="AgentActionExtensions.Parse"/> — unknown token → 400
///     <c>INVALID_ROLE_ACTION</c>.</item>
///   <item>The pair is a valid taxonomy cell per
///     <see cref="RolePhaseMap.IsRoleEligibleForPhase"/> — known-but-ineligible
///     (e.g. developer/deploy) → 400 <c>INELIGIBLE_ROLE_ACTION</c>.</item>
/// </list>
/// This prevents the prompt endpoint from doing a store round-trip and then a 404
/// for a pair that the taxonomy guarantees will never have data, surfacing it as a
/// cleaner 400 (bad input) instead.
/// </para>
/// </summary>
internal static class RoleActionParsing
{
    /// <summary>
    /// Parse and taxonomy-validate a <c>(role, action)</c> pair at the HTTP
    /// boundary. Returns <c>false</c> with a 400 <paramref name="error"/> result
    /// when the token is unknown (<c>INVALID_ROLE_ACTION</c>) OR when the pair is
    /// known-but-ineligible (<c>INELIGIBLE_ROLE_ACTION</c>).
    /// </summary>
    internal static bool TryParsePair(
        string? role,
        string? action,
        out AgentRole parsedRole,
        out AgentAction parsedAction,
        out IResult error)
    {
        parsedRole = default;
        parsedAction = default;
        error = Results.Empty;

        if (string.IsNullOrWhiteSpace(role) || string.IsNullOrWhiteSpace(action))
        {
            error = Results.BadRequest(new { error = "Both role and action are required.", code = "INVALID_ROLE_ACTION" });
            return false;
        }

        try
        {
            parsedRole = AgentRoleExtensions.Parse(role);
            parsedAction = AgentActionExtensions.Parse(action);
        }
        catch (ArgumentException ex)
        {
            error = Results.BadRequest(new { error = ex.Message, code = "INVALID_ROLE_ACTION" });
            return false;
        }

        // Known tokens but the role doesn't own this action (e.g. developer/deploy):
        // there is no taxonomy cell and hence no system default. Reject up-front as a
        // 400 (bad key) rather than let the caller attempt a store query and get a
        // 404 — this is a malformed request, not a missing resource.
        if (!RolePhaseMap.IsRoleEligibleForPhase(parsedAction.ToWire(), parsedRole.ToWire()))
        {
            error = Results.BadRequest(new
            {
                error = $"(role='{parsedRole.ToWire()}', action='{parsedAction.ToWire()}') is not a valid taxonomy cell.",
                code = "INELIGIBLE_ROLE_ACTION",
            });
            return false;
        }

        return true;
    }

    /// <summary>
    /// The prompt endpoints' check: a known role, and an action the prompt store lists for it. Conventions stay on
    /// the typed <see cref="TryParsePair"/>: their store is keyed by <see cref="AgentAction"/>.
    /// </summary>
    internal static bool TryParsePrompt(string? role, string? action, PublishedPromptState published, out IResult error)
    {
        error = Results.Empty;
        if (string.IsNullOrWhiteSpace(role) || string.IsNullOrWhiteSpace(action))
        {
            error = Results.BadRequest(new { error = "Both role and action are required.", code = "INVALID_ROLE_ACTION" });
            return false;
        }

        var knownRole = RolePhaseMap.NormalizeRole(role);
        if (RolePhaseMap.ValidRoles.Contains(knownRole) && published.MayDo(knownRole, action)) return true;
        var known = RolePhaseMap.ValidRoles.Contains(knownRole)
                    && (RolePhaseMap.ValidActions.Contains(action) || RolePhaseMap.ValidRoles.Any(r => published.MayDo(r, action)));
        error = known
            ? Results.BadRequest(new { error = $"Role '{role}' has no action '{action}'.", code = "INELIGIBLE_ROLE_ACTION" })
            : Results.BadRequest(new { error = $"Unknown role or action: '{role}', '{action}'.", code = "INVALID_ROLE_ACTION" });
        return false;
    }

    /// <summary>
    /// An override is saved and deleted only under the role's own name: resolution reads it by that name, so one saved
    /// under an old name would never be used.
    /// </summary>
    internal static bool TryCanonicalRole(string role, out IResult error)
    {
        error = Results.Empty;
        if (RolePhaseMap.ValidRoles.Contains(role)) return true;
        var canonical = RolePhaseMap.NormalizeRole(role.ToLowerInvariant());
        error = Results.BadRequest(new
        {
            error = RolePhaseMap.ValidRoles.Contains(canonical)
                ? $"Prompts of role '{role}' are kept under '{canonical}'. Use '{canonical}'."
                : $"Unknown role '{role}'. Roles: {string.Join(", ", RolePhaseMap.ValidRoles.Order())}.",
            code = "INVALID_ROLE",
        });
        return false;
    }
}
