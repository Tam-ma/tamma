using System.Collections.Frozen;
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
/// <para>Fail closed: a workflow not listed can't be started this way, and a dispatch with any input
/// not listed for its workflow is refused whole, naming the inputs. A model also can't pass its own
/// text off as the tracker's issue: workflows that trust a supplied issue's labels as triage
/// (<c>single-issue-cycle</c>'s <c>workItemJson</c>, <c>triage-item-cycle</c>'s <c>itemJson</c>) get
/// only the issue number, and the server fetches the issue. A person starts other workflows through the tenant start endpoint
/// (<see cref="Tamma.Api.Endpoints.TenantStartableWorkflows"/>), which this list is a subset of.
/// <c>tenantId</c> and <c>repository</c> are always set by the server after the access checks.</para>
/// </summary>
public static class ModelStartableWorkflows
{
    /// <summary>Workflow definition id → the input keys a model may set (exact spelling).</summary>
    public static readonly FrozenDictionary<string, FrozenSet<string>> AllowedInputs =
        new Dictionary<string, FrozenSet<string>>(StringComparer.Ordinal)
        {
            // The issue is fetched by number; a supplied workItemJson would be trusted as triage.
            ["single-issue-cycle"] = Keys("issueNumber", "baseBranch"),
            ["issue-triage"] = Keys(),
            ["issue-decomposition"] = Keys("issueId", "issueNumber", "issueTitle", "workItemJson", "findings"),
            ["plan-generation"] = Keys("issueId", "issueNumber", "workItemJson", "poSummary"),
            ["research"] = Keys("issueId", "issueNumber", "topic", "workItemJson"),
            ["design-proposal"] = Keys("issueId", "issueNumber", "requirement", "constraints", "conventions"),
            ["adr-authoring"] = Keys("issueId", "issueNumber", "workItemJson", "decisionContext", "audience"),
            ["backlog-prioritization"] = Keys("backlogScope", "itemsJson"),
            // issueLabels overrides the tenant's auto-labels (which issues the loop picks up): policy.
            ["adl-orchestrator"] = Keys("baseBranch"),
            // Story D15-26 — live status-answer flow (classify → read-only gather → reconcile → answer → fix-stale).
            ["status-answer"] = Keys("question", "issueId", "pullRequestNumber", "workflowInstanceId"),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>
    /// Inputs that are policy or identity, never settable by a model for any workflow (any letter
    /// case). <see cref="IsPolicyInput"/> also refuses names shaped like these.
    /// </summary>
    public static readonly FrozenSet<string> DeniedInputNames = new[]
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
        // which issues the autonomous loop picks up: the tenant's setting
        "issueLabels", "autoLabels", "labels",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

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
        new("labels?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
    };

    /// <summary>The workflows that start only with an <c>issueNumber</c>: without one, the cycle would pick its own issue.</summary>
    public static readonly FrozenSet<string> IssueNumberRequired = Keys("single-issue-cycle");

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
    /// Check a dispatch a model wrote. Allowed only when <paramref name="workflow"/> is listed and every
    /// input key is listed for it (exact spelling) and is not policy. An <c>issueId</c> must name an
    /// issue in <paramref name="repository"/> (<c>owner/repo#N</c>, N a positive whole number), an
    /// <c>issueNumber</c> must be a positive whole number that fits an int (a JSON number, not text),
    /// and <see cref="IssueNumberRequired"/> workflows need one. Otherwise nothing starts: the
    /// result names every refused key and what the workflow does accept.
    /// </summary>
    public static ModelStartCheck Check(string? workflow, string? repository, IReadOnlyDictionary<string, object>? input)
    {
        if (workflow is null || !AllowedInputs.TryGetValue(workflow, out var allowed))
            return ModelStartCheck.Refused(NotStartableReason(workflow), Array.Empty<string>());

        var kept = new Dictionary<string, object>(StringComparer.Ordinal);
        var rejected = new List<string>();
        foreach (var (key, value) in input ?? new Dictionary<string, object>())
        {
            if (allowed.Contains(key) && !IsPolicyInput(key)
                && (key != "issueId" || IsIssueOf(value, repository))
                && (key != "issueNumber" || IsIssueNumber(value)))
                kept[key] = value;
            else
                rejected.Add(key);
        }
        var numberMissing = IssueNumberRequired.Contains(workflow) && !kept.ContainsKey("issueNumber") && !rejected.Contains("issueNumber");
        if (numberMissing)
            rejected.Add("issueNumber");
        if (rejected.Count == 0)
            return new ModelStartCheck(true, null, Array.Empty<string>(), kept);

        var accepts = allowed.Count == 0 ? "no inputs" : string.Join(", ", allowed.OrderBy(k => k, StringComparer.Ordinal));
        var reason = $"'{workflow}' was not started: a model can't set {string.Join(", ", rejected)}. It accepts {accepts}.";
        if (rejected.Contains("issueId") && allowed.Contains("issueId"))
            reason += $" An issueId must name an issue in {repository?.Trim()} ({repository?.Trim()}#N, N a positive whole number).";
        if (numberMissing)
            reason += " An issueNumber is required.";
        else if (rejected.Contains("issueNumber") && allowed.Contains("issueNumber"))
            reason += " An issueNumber must be a positive whole number (a JSON number).";
        return ModelStartCheck.Refused(reason, rejected);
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
        if (text is null || repo.Length == 0) return false;
        var id = text.Trim();
        if (!id.StartsWith(repo + "#", StringComparison.OrdinalIgnoreCase)) return false;
        var number = id[(repo.Length + 1)..];
        return number.Length > 0 && number.All(char.IsAsciiDigit)
            && int.TryParse(number, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
            && n > 0;
    }

    /// <summary>A positive whole number that fits an int: a JSON number from the tool, or a number a caller built.</summary>
    private static bool IsIssueNumber(object? value) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.Number } e => e.TryGetInt32(out var n) && n > 0,
        int n => n > 0,
        long n => n is > 0 and <= int.MaxValue,
        short n => n > 0,
        _ => false,
    };

    private static FrozenSet<string> Keys(params string[] keys) => keys.ToFrozenSet(StringComparer.Ordinal);
}

/// <summary>
/// The result of <see cref="ModelStartableWorkflows.Check"/>: whether the dispatch may start, why not,
/// the input keys that were refused, and the input to start with (empty when refused).
/// </summary>
public sealed record ModelStartCheck(
    bool Allowed, string? Reason, IReadOnlyList<string> RejectedKeys, Dictionary<string, object> Input)
{
    public static ModelStartCheck Refused(string reason, IReadOnlyList<string> rejectedKeys)
        => new(false, reason, rejectedKeys, new Dictionary<string, object>());
}
