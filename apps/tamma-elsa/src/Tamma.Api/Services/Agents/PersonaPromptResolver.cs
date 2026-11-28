using Microsoft.Extensions.Logging;
using Tamma.Api.Services.PromptStore;
using Tamma.Core;

namespace Tamma.Api.Services.Agents;

/// <summary>
/// Story 32-15 — default <see cref="IPersonaPromptResolver"/> over the Epic 27
/// <see cref="PromptStoreService"/>. Reads the persona's system/role prompt from
/// the prompt store keyed <c>(principal, role, action)</c> and fails loud on a
/// miss (<c>PROMPT_UNRESOLVED</c>) — personas carry no prompts, so a missing
/// Epic 27 prompt is a hard error, never an empty/plain fallback
/// (<c>feedback_resolution_no_empty_fallback</c>).
///
/// </summary>
public sealed class PersonaPromptResolver : IPersonaPromptResolver
{
    private readonly PromptStoreService _promptStore;
    private readonly ILogger<PersonaPromptResolver>? _logger;

    public PersonaPromptResolver(
        PromptStoreService promptStore,
        ILogger<PersonaPromptResolver>? logger = null)
    {
        _promptStore = promptStore;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<string> ResolveAsync(
        Principal principal, string role, string? action, CancellationToken ct = default)
    {
        _ = ct;
        if (principal.TenantId is not Guid tenantId || tenantId == Guid.Empty)
            throw NotResolved(role, action, principal);

        _logger?.LogDebug("Resolving persona prompt for tenant {TenantId}, role {Role}, action {Action}",
            tenantId, role, action);

        // action present → role+action prompt (the store is already fail-loud).
        // We take its SystemPrompt half (the persona's system/role identity).
        if (!string.IsNullOrEmpty(action))
        {
            ResolvedPrompt resolved = await _promptStore.ResolveRoleActionForTenantAsync(
                tenantId, role, action);

            var text = resolved.SystemPrompt;
            if (string.IsNullOrWhiteSpace(text))
            {
                // A role+action resolved but its system half is empty — still a
                // miss for a PERSONA (which needs a system/role prompt). Fail loud.
                throw NotResolved(role, action, principal);
            }
            return text;
        }

        // action null → role-system (identity preamble) prompt. The store
        // returns null when there is neither an override NOR a shipped default.
        var roleSystem = await _promptStore.ResolveRoleSystemForTenantAsync(tenantId, role);

        if (string.IsNullOrWhiteSpace(roleSystem))
        {
            throw NotResolved(role, action, principal);
        }
        return roleSystem;
    }

    private static TammaError NotResolved(string role, string? action, Principal principal)
        => new(
            "PROMPT_UNRESOLVED",
            $"No Epic 27 prompt for (role='{role}', action='{action ?? "(role-system)"}'); "
            + "personas carry no prompts and there is no empty/plain fallback "
            + "(tenant/user → system → error).",
            new Dictionary<string, object?>
            {
                ["role"] = role,
                ["action"] = action,
                ["tenantId"] = principal.TenantId,
                ["userId"] = principal.UserId,
            },
            retryable: false,
            severity: TammaErrorSeverity.High);
}
