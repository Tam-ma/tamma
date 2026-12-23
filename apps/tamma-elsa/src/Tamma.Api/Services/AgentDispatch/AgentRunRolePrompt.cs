using System.Text.Json;
using System.Text.Json.Nodes;
using Tamma.Activities.LlmCall.Tools;
using Tamma.Api.Services.Agents;
using Tamma.Api.Services.PromptStore;
using Tamma.Api.Services.PromptStore.Published;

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

/// <summary>
/// The SaaS implementation. The system part comes from the agent the tenant chose for the role
/// (a custom agent's own prompt, or a persona's role prompt from the prompt store), exactly as
/// on a model call (<see cref="ManagedAgent"/>), so a coding run and a model call for the same
/// role answer with the same identity and rules. The task part is the role+action template from
/// the prompt store (tenant override, else the shipped file), rendered with the run's variables.
/// </summary>
public sealed class PromptStoreAgentRunPromptRenderer : IAgentRunPromptRenderer
{
    private readonly PromptStoreService _store;
    private readonly IAgentResolverService _agents;

    public PromptStoreAgentRunPromptRenderer(PromptStoreService store, IAgentResolverService agents)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _agents = agents ?? throw new ArgumentNullException(nameof(agents));
    }

    public async Task<string> RenderAsync(
        Guid tenantId, string role, string action,
        IReadOnlyDictionary<string, string> variables, CancellationToken ct)
    {
        // Fails loud (AGENT.RESOLVE.*) when the tenant has no usable agent for the role,
        // the same as a model call; the caller refuses the dispatch.
        var agent = await _agents.ResolveForRoleAsync(role, action, ct).ConfigureAwait(false);
        // The agent's system prompt is rendered and checked with the task: it is the one sent.
        var (_, rendered) = await _store.RenderRoleActionAsync(null, tenantId, role, action, variables, agent.SystemPrompt)
            .ConfigureAwait(false);
        return $"{rendered.SystemPrompt}\n\n{rendered.UserPrompt}";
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
    /// Both must be set, the role must be known, and the prompt store must list the action for it
    /// (the typed <see cref="RolePhaseMap"/> without a store). Returns the reason when not.
    /// </summary>
    public static string? Validate(string? role, string? action, PublishedPromptState? published = null)
    {
        if (string.IsNullOrWhiteSpace(role) || string.IsNullOrWhiteSpace(action))
            return "An agent run needs both a role and an action, or neither.";
        role = role.Trim();
        action = action.Trim();
        if (!RolePhaseMap.ValidRoles.Contains(role))
            return "Unknown agent role.";
        published ??= new PublishedPromptState();
        if (published.MayDo(role, action)) return null;
        return RolePhaseMap.ValidActions.Contains(action) || RolePhaseMap.ValidRoles.Any(r => published.MayDo(r, action))
            ? $"Role '{role}' may not perform action '{action}'."
            : "Unknown agent action.";
    }

    /// <summary>The variables the coding prompts read (role, workItemJson, planJson,
    /// currentTask, conventions, codeContext), and each top-level value of the plan under its own
    /// name (request, task, change, ...). A plan value never replaces one of the first six.</summary>
    public static IReadOnlyDictionary<string, string> Variables(
        string role, string? workItemJson, IReadOnlyDictionary<string, string>? inputs)
    {
        var plan = Input(inputs, "plan_json");
        var conventions = Input(inputs, "agent_config_json");
        var workItem = workItemJson ?? string.Empty;
        if (workItem.Length > MaxWorkItemChars)
            workItem = workItem[..MaxWorkItemChars] + "\n[work item truncated]";
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["role"] = role,
            ["workItemJson"] = workItem,
            ["planJson"] = plan,
            ["currentTask"] = plan,
            ["conventions"] = conventions == "{}" ? string.Empty : conventions,
            ["codeContext"] = "", // Nothing to send: the run has the checkout itself.
        };
        foreach (var (name, value) in PlanValues(plan)) variables.TryAdd(name, value);
        return variables;
    }

    private static IEnumerable<KeyValuePair<string, string>> PlanValues(string plan)
    {
        JsonObject? values;
        try
        {
            values = JsonNode.Parse(plan) as JsonObject;
            _ = values?.Count; // reads the object, so a repeated key fails here
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            // AddToPlan refuses this plan with a reason.
            yield break;
        }
        foreach (var (name, value) in values ?? [])
        {
            // A missing value stays missing: a prompt that requires it fails before the run.
            if (value is null) continue;
            yield return new(name, value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString());
        }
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
