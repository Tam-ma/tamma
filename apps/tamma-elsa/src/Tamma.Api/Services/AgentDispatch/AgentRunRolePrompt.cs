using System.Text.Json;
using System.Text.Json.Nodes;
using Tamma.Activities.LlmCall.Tools;
using Tamma.Api.Services.Agents;
using Tamma.Api.Services.PromptStore;

namespace Tamma.Api.Services.AgentDispatch;

/// <summary>
/// Renders the role + action prompt for one coding-agent run. Kept behind an interface so
/// the mediation service can be tested without the prompt store.
/// </summary>
public interface IAgentRunPromptRenderer
{
    /// <summary>The tenant's resolved prompt for <paramref name="role"/> / <paramref name="action"/>
    /// (role system prompt, then the role+action prompt), rendered with <paramref name="variables"/>.
    /// Throws when no prompt resolves.</summary>
    Task<string> RenderAsync(
        Guid tenantId, string role, string action,
        IReadOnlyDictionary<string, string> variables, CancellationToken ct);
}

/// <summary>The prompt store implementation: tenant override first, then the system default.</summary>
public sealed class PromptStoreAgentRunPromptRenderer : IAgentRunPromptRenderer
{
    private readonly PromptStoreService _store;

    public PromptStoreAgentRunPromptRenderer(PromptStoreService store)
        => _store = store ?? throw new ArgumentNullException(nameof(store));

    public async Task<string> RenderAsync(
        Guid tenantId, string role, string action,
        IReadOnlyDictionary<string, string> variables, CancellationToken ct)
    {
        var (_, rendered) = await _store.RenderRoleActionAsync(null, tenantId, role, action, variables)
            .ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(rendered.SystemPrompt)
            ? rendered.UserPrompt
            : $"{rendered.SystemPrompt}\n\n{rendered.UserPrompt}";
    }
}

/// <summary>
/// Pure helpers for the role and action on an agent dispatch. The prompt travels inside the
/// existing <c>plan_json</c> input (keys <see cref="RoleKey"/>, <see cref="ActionKey"/>,
/// <see cref="PromptKey"/>). The API checks that the installed runner reads these keys.
/// </summary>
public static class AgentRunRolePrompt
{
    public const string RoleKey = "tammaRole";
    public const string ActionKey = "tammaAction";
    public const string PromptKey = "tammaPrompt";

    /// <summary>GitHub caps the workflow_dispatch inputs payload at 65,535 characters.</summary>
    public const int MaxInputsPayloadLength = 65_535;

    /// <summary>The work item in the prompt is capped so a long issue cannot push the plan past the input limit.</summary>
    internal const int MaxWorkItemChars = 16_000;

    /// <summary>True when the request names a role or an action.</summary>
    public static bool IsRequested(string? role, string? action)
        => !string.IsNullOrWhiteSpace(role) || !string.IsNullOrWhiteSpace(action);

    /// <summary>
    /// Both must be set, be known <see cref="AgentRole"/> / <see cref="AgentAction"/> wires,
    /// and be an eligible pair in <see cref="RolePhaseMap"/>. Returns the reason when not.
    /// </summary>
    public static string? Validate(string? role, string? action)
    {
        if (string.IsNullOrWhiteSpace(role) || string.IsNullOrWhiteSpace(action))
            return "An agent run needs both a role and an action, or neither.";
        if (!RolePhaseMap.ValidRoles.Contains(role.Trim()))
            return "Unknown agent role.";
        if (!RolePhaseMap.ValidActions.Contains(action.Trim()))
            return "Unknown agent action.";
        if (!RolePhaseMap.IsRoleEligibleForPhase(action.Trim(), role.Trim()))
            return $"Role '{role}' may not perform action '{action}'.";
        return null;
    }

    /// <summary>The variables the coding prompts read (role, workItemJson, planJson,
    /// currentTask, conventions, codeContext), taken from the dispatch.</summary>
    public static IReadOnlyDictionary<string, string> Variables(
        string role, string? workItemJson, IReadOnlyDictionary<string, string>? inputs)
    {
        var plan = Input(inputs, "plan_json");
        var conventions = Input(inputs, "agent_config_json");
        var workItem = workItemJson ?? string.Empty;
        if (workItem.Length > MaxWorkItemChars)
            workItem = workItem[..MaxWorkItemChars] + "\n[work item truncated]";
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["role"] = role,
            ["workItemJson"] = workItem,
            ["planJson"] = plan,
            ["currentTask"] = plan,
            ["conventions"] = conventions == "{}" ? string.Empty : conventions,
            ["codeContext"] = "Read the code in the checkout.",
        };
    }

    public static (string? Plan, string? Error) AddToPlan(string? planJson, string role, string action, string prompt)
    {
        try
        {
            var plan = JsonNode.Parse(string.IsNullOrWhiteSpace(planJson) ? "{}" : planJson) as JsonObject;
            if (plan is null)
                return (null, "The agent run's plan_json must be a JSON object.");
            if (ContainsSecret(plan))
                return (null, "The agent run's plan contains a possible credential.");

            plan[RoleKey] = role;
            plan[ActionKey] = action;
            plan[PromptKey] = prompt;
            return (plan.ToJsonString(), null);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return (null, "The agent run's plan_json must be a valid JSON object with unique keys.");
        }
    }

    public static bool HasRoleMetadata(string? planJson)
    {
        if (string.IsNullOrWhiteSpace(planJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(planJson);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && (root.TryGetProperty(RoleKey, out _) || root.TryGetProperty(ActionKey, out _)
                    || root.TryGetProperty(PromptKey, out _));
        }
        catch (JsonException)
        {
            // Legacy role-free runs can pass a plan that the API does not parse.
            return false;
        }
    }

    public static bool ContainsSecret(string value) => ToolOutputHelper.RedactSecrets(value) != value;

    public static bool ContextContainsSecret(string context)
    {
        if (ContainsSecret(context)) return true;
        try
        {
            return ContainsSecret(JsonNode.Parse(context));
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            // The engine can also send plain-text work item context or conventions.
            return false;
        }
    }

    private static bool ContainsSecret(JsonNode? value) => value switch
    {
        JsonObject obj => obj.Any(property => property.Value is JsonValue scalar
            && scalar.TryGetValue<string>(out var text)
                ? ContainsSecret($"{property.Key}={text}")
                : ContainsSecret(property.Value)),
        JsonArray array => array.Any(ContainsSecret),
        JsonValue scalar when scalar.TryGetValue<string>(out var text) => ContainsSecret(text),
        _ => false,
    };

    private static string Input(IReadOnlyDictionary<string, string>? inputs, string key)
        => inputs is not null && inputs.TryGetValue(key, out var v) && v is not null ? v : string.Empty;
}
