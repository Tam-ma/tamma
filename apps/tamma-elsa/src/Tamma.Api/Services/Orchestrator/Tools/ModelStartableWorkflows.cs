using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tamma.Api.Services.Orchestrator.Tools;

/// <summary>
/// The workflows a model may start through <c>workflow_control</c> (a chat user's turn, or the
/// orchestrator's own acceptance and escalation turns), and for each the inputs the model may set.
/// The model writes the dispatch, so a prompt-injected model must not start an internal workflow
/// (the document lifecycle, a review, a production rollback) or set policy: who accepts, which
/// approvals are needed, autonomy, providers, tools, the tenant or the repository.
///
/// <para>Fail closed: a workflow not listed can't be started this way, and an input not listed is
/// dropped and reported. A person starts other workflows through the tenant start endpoint
/// (<see cref="Tamma.Api.Endpoints.TenantStartableWorkflows"/>), which this list is a subset of.
/// <c>tenantId</c> and <c>repository</c> are always set by the server after the access checks.</para>
/// </summary>
public static class ModelStartableWorkflows
{
    /// <summary>Workflow definition id → the input keys a model may set (exact spelling).</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> AllowedInputs =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["single-issue-cycle"] = Keys("issueNumber", "baseBranch", "workItemJson"),
            ["issue-triage"] = Keys(),
            ["triage-item-cycle"] = Keys("itemJson"),
            ["issue-decomposition"] = Keys("issueId", "issueNumber", "issueTitle", "workItemJson", "findings"),
            ["plan-generation"] = Keys("issueId", "issueNumber", "workItemJson", "poSummary"),
            ["research"] = Keys("issueId", "issueNumber", "topic", "workItemJson"),
            ["design-proposal"] = Keys("issueId", "issueNumber", "requirement", "constraints", "conventions"),
            ["adr-authoring"] = Keys("issueId", "issueNumber", "workItemJson", "decisionContext", "audience"),
            ["backlog-prioritization"] = Keys("backlogScope", "itemsJson"),
            ["adl-orchestrator"] = Keys("baseBranch", "issueLabels"),
        };

    /// <summary>
    /// Inputs that are policy or identity, never settable by a model for any workflow (any letter
    /// case). <see cref="IsPolicyInput"/> also refuses names shaped like these.
    /// </summary>
    public static readonly IReadOnlySet<string> DeniedInputNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // who accepts and how documents are reviewed
        "acceptanceRulesJson", "panelRulesJson", "panelDecisionRule", "reviewersJson", "reviewerIds",
        "reviewerRole", "reviewWorkflowDefinitionId", "deliveryWorkflowDefinitionId",
        "decisionExpiryMinutes",
        // approvals, autonomy, providers, tools, loop configuration
        "requireDevApproval", "requireStagingApproval", "requireProdApproval",
        "autonomyLevel", "dial", "providerChain", "allowedProviders", "provider", "model",
        "enableTools", "producerEnableTools", "tools", "allowedTools", "configJson",
        "maxBasicRetries", "maxDebugRetries",
        // tenant, repository and identity: set by the server
        "tenantId", "repository", "repositoryUrl", "repo", "botAssignee", "juniorId",
        "initiatedBy", "conversationId", "chatTurnId", "correlationId", "sessionId",
        // the lifecycle's own wiring
        "documentType", "producerRole", "producerAction", "producerVariablesJson",
        "feedbackVariableName", "validationContextJson", "parentDocumentId", "contextIds", "skillLevel",
    };

    private static readonly Regex[] PolicyShapes =
    {
        new("rules?(json)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("^require.*approval$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("autonom|dial", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("provider|model", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("tools?$|enabletools", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("^(tenant|repo)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("config", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("approv|reviewer|decider|acceptor", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("definitionid$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("session|expir|retr(y|ies)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("^producer|^document(type|id)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
    };

    /// <summary>Whether <paramref name="input"/> is policy or identity: denied by name or by shape.</summary>
    public static bool IsPolicyInput(string input)
        => DeniedInputNames.Contains(input) || PolicyShapes.Any(p => p.IsMatch(input));

    /// <summary>Whether a model may start <paramref name="workflow"/>.</summary>
    public static bool IsStartable(string? workflow)
        => workflow is not null && AllowedInputs.ContainsKey(workflow);

    /// <summary>The plain refusal for a workflow a model may not start, naming those it may.</summary>
    public static string NotStartableReason(string? workflow)
        => $"'{workflow}' can't be started from chat or by the orchestrator. "
           + $"These can: {string.Join(", ", AllowedInputs.Keys.OrderBy(k => k, StringComparer.Ordinal))}. "
           + "A person can start others from the Tamma UI.";

    /// <summary>
    /// Keep only the inputs a model may set for <paramref name="workflow"/>, and name the rest. An
    /// <c>issueId</c> is kept only when it names an issue in <paramref name="repository"/>
    /// (<c>owner/repo#N</c>). Throws for a workflow that is not startable; check
    /// <see cref="IsStartable"/> first.
    /// </summary>
    public static (Dictionary<string, object> Kept, List<string> Dropped) Filter(
        string workflow, string? repository, IReadOnlyDictionary<string, object>? input)
    {
        if (!AllowedInputs.TryGetValue(workflow, out var allowed))
            throw new InvalidOperationException(NotStartableReason(workflow));

        var kept = new Dictionary<string, object>(StringComparer.Ordinal);
        var dropped = new List<string>();
        foreach (var (key, value) in input ?? new Dictionary<string, object>())
        {
            var ok = allowed.Contains(key) && !IsPolicyInput(key)
                && (key != "issueId" || IsIssueOf(value, repository));
            if (ok)
                kept[key] = value;
            else
                dropped.Add(key);
        }
        return (kept, dropped);
    }

    private static bool IsIssueOf(object? value, string? repository)
    {
        var text = value switch
        {
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
            _ => null,
        };
        var repo = repository?.Trim() ?? "";
        return text is not null && repo.Length > 0
            && text.Trim().StartsWith(repo + "#", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlySet<string> Keys(params string[] keys) => new HashSet<string>(keys, StringComparer.Ordinal);
}
