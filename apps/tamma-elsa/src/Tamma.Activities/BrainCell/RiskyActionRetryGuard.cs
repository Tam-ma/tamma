using System.Text.Json;
using Tamma.Core.Actions;

namespace Tamma.Activities.BrainCell;

/// <summary>Outcome of evaluating whether a step's actions are safe to repeat after a temporary error.</summary>
public enum RiskyRetryVerdict
{
    /// <summary>The step has no risky / outside-effect action and may be retried without an external check.</summary>
    SafeToRetry,

    /// <summary>The step has a risky action, and the receipt verified it did NOT happen (<c>effect_status: not_applied</c>).</summary>
    VerifiedNotApplied,

    /// <summary>The step's risky action ALREADY happened (<c>effect_status: already_applied</c>): never repeat it.</summary>
    AlreadyApplied,

    /// <summary>The step has a risky action and Desktop has not yet checked whether it happened (<c>effect_status</c> absent): ask Desktop to check first.</summary>
    NeedsCheck,

    /// <summary>The step has a risky action and Desktop could not verify whether it happened (<c>effect_status: unknown</c>): do not repeat, route to Orchestrator then person.</summary>
    CannotVerify,
}

/// <param name="Verdict">Whether repeating the step is allowed.</param>
/// <param name="IsRisky">True when the step includes any action with an outside effect.</param>
/// <param name="RiskyActions">Identifiers of the risky actions detected from the step's action key metadata.</param>
/// <param name="ReasonCode">Closed lasting error reason when repeating is blocked; null when retrying is allowed.</param>
/// <param name="CheckKind">Closed kind of external check Desktop should perform when <paramref name="IsRisky"/> is true.</param>
public sealed record RiskyRetryDecision(
    RiskyRetryVerdict Verdict,
    bool IsRisky,
    IReadOnlyList<string> RiskyActions,
    string? ReasonCode,
    string? CheckKind = null)
{
    public bool MayRetry => Verdict is RiskyRetryVerdict.SafeToRetry or RiskyRetryVerdict.VerifiedNotApplied;
}

/// <summary>
/// Enforces Rule C purely from existing action key metadata (<see cref="ActionCatalog"/> and the step's
/// <c>exact_calls</c> / <c>allowed_tools</c> / <c>read_only</c> / <c>approval_policy</c>) — never from a hard-coded
/// list of flows. Any action with an outside effect (commit, push, pull request, merge, issue, comment, deploy,
/// shell command, MCP tool, or unknown action) must be checked as <c>not_applied</c> before it is repeated;
/// if it cannot be checked, it is treated as a lasting error and never repeated automatically.
/// </summary>
public static class RiskyActionRetryGuard
{
    public const string EffectNotApplied = "not_applied";
    public const string EffectAlreadyApplied = "already_applied";
    public const string EffectUnknown = "unknown";

    // Closed check kinds sent in Decision.check_effect so Desktop knows exactly what external state to inspect.
    public const string CheckCommit = "commit";
    public const string CheckPush = "push";
    public const string CheckPullRequest = "pull_request";
    public const string CheckMerge = "merge";
    public const string CheckIssue = "issue";
    public const string CheckComment = "comment";
    public const string CheckDeploy = "deploy";
    public const string CheckExternal = "external";

    /// <summary>Closed set of valid wire values for <c>StepReceipt.effect_status</c>.</summary>
    public static bool IsValidEffectStatus(string? status)
        => status is EffectNotApplied or EffectAlreadyApplied or EffectUnknown;

    /// <summary>Closed set of valid wire values for <c>EffectCheckBody.check_kind</c>.</summary>
    public static bool IsValidCheckKind(string? kind)
        => kind is CheckCommit or CheckPush or CheckPullRequest or CheckMerge or CheckIssue or CheckComment or CheckDeploy or CheckExternal;

    /// <summary>
    /// Maps detected risky action keys to the closed check kind telling Desktop what to inspect:
    /// commit (HEAD / working tree), push (remote branch ref), pull_request (forge PR for head→base),
    /// merge (PR merged / commit on base), issue (tracker issue), comment (issue/PR comment), deploy (deployment ref), or external.
    /// </summary>
    public static string ClassifyCheckKind(IReadOnlyList<string> riskyActions)
    {
        foreach (var action in riskyActions)
        {
            var a = action.ToLowerInvariant();
            if (a.Contains("merge", StringComparison.Ordinal)) return CheckMerge;
            if (a.Contains("pull_request", StringComparison.Ordinal) || a.Contains("open_pr", StringComparison.Ordinal) || a.Contains("forge.pr.open", StringComparison.Ordinal)) return CheckPullRequest;
            if (a.Contains("push", StringComparison.Ordinal)) return CheckPush;
            if (a.Contains("commit", StringComparison.Ordinal)) return CheckCommit;
            if (a.Contains("comment", StringComparison.Ordinal)) return CheckComment;
            if (a.Contains("issue", StringComparison.Ordinal) || a.Contains("file_issue", StringComparison.Ordinal) || a.Contains("label", StringComparison.Ordinal)) return CheckIssue;
            if (a.Contains("deploy", StringComparison.Ordinal) || a.Contains("release", StringComparison.Ordinal) || a.Contains("publish", StringComparison.Ordinal)) return CheckDeploy;
        }
        return CheckExternal;
    }

    /// <summary>Tools that stay strictly inside the local workspace without spawning arbitrary external commands.</summary>
    private static readonly HashSet<string> s_safeTools = new(StringComparer.Ordinal)
    {
        "read", "grep", "glob", "edit", "write",
        "git_read", "forge_read", "tracker_read",
        "file_read", "file_write", "search_code",
        "git_operations.read", "issue_read", "document_get", "document_lineage",
        "event_store_query", "log_search", "kb_search", "rag_query", "get_acceptance_rules",
    };

    /// <summary>Non-mutating call keys when no external <c>CatalogCalls</c> lookup delegate is supplied.</summary>
    private static readonly HashSet<(string Type, string Key)> s_nonMutatingFallbackCalls = new()
    {
        ("git_action", "hygiene_check"),
        ("git_action", "propose"),
        ("hygiene_action", "scan"),
        ("hygiene_action", "propose"),
        ("tracker_action", "forge.pr.checks.wait"),
        ("tracker_action", "local_flow.run"),
    };

    /// <summary>
    /// Evaluates whether the step described by <paramref name="stepJson"/> may be automatically retried
    /// given <paramref name="receiptJson"/>.
    /// </summary>
    /// <param name="stepJson">Wire <c>InternalStep</c> JSON handed to the client.</param>
    /// <param name="receiptJson">Wire <c>StepReceipt</c> JSON returned by the client.</param>
    /// <param name="callChangesLookup">
    /// Optional lookup <c>(callType, callKey) =&gt; bool?</c> backed by <c>CatalogCalls.Find(type, key)?.Changes</c>.
    /// Null means unknown (fail closed unless matched by <see cref="ActionCatalog"/> or built-in read-only types).
    /// </param>
    public static RiskyRetryDecision Evaluate(
        string? stepJson,
        string? receiptJson,
        Func<string, string?, bool?>? callChangesLookup = null)
    {
        var riskyActions = FindRiskyActions(stepJson, callChangesLookup);
        if (riskyActions.Count == 0)
            return new RiskyRetryDecision(RiskyRetryVerdict.SafeToRetry, IsRisky: false, riskyActions, null);

        var effectStatus = ReadEffectStatus(receiptJson);
        var checkKind = ClassifyCheckKind(riskyActions);
        return effectStatus switch
        {
            EffectNotApplied => new RiskyRetryDecision(RiskyRetryVerdict.VerifiedNotApplied, IsRisky: true, riskyActions, null, checkKind),
            EffectAlreadyApplied => new RiskyRetryDecision(RiskyRetryVerdict.AlreadyApplied, IsRisky: true, riskyActions, StepErrorClassifier.ActionAlreadyApplied, checkKind),
            EffectUnknown => new RiskyRetryDecision(RiskyRetryVerdict.CannotVerify, IsRisky: true, riskyActions, StepErrorClassifier.RiskyActionUnverified, checkKind),
            _ => new RiskyRetryDecision(RiskyRetryVerdict.NeedsCheck, IsRisky: true, riskyActions, StepErrorClassifier.RiskyActionUnverified, checkKind),
        };
    }

    /// <summary>Extracts the validated <c>effect_status</c> from a receipt JSON string, or null when absent/invalid.</summary>
    public static string? ReadEffectStatus(string? receiptJson)
    {
        if (string.IsNullOrWhiteSpace(receiptJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("effect_status", out var prop)
                && prop.ValueKind == JsonValueKind.String
                && IsValidEffectStatus(prop.GetString()))
                return prop.GetString();
        }
        catch (JsonException) { }
        return null;
    }

    /// <summary>
    /// Determines whether an <see cref="ActionDescriptor"/> from <see cref="ActionCatalog"/> represents an
    /// action with an outside or irreversible effect.
    /// </summary>
    public static bool IsRiskyDescriptor(ActionDescriptor descriptor)
    {
        if (descriptor.Risk == ActionRisk.ReadOnly) return false;
        if (descriptor.Risk is ActionRisk.Destructive or ActionRisk.Command) return true;
        if (!descriptor.Reversible) return true;
        return descriptor.Group is ActionGroup.SourceControlWrite
            or ActionGroup.IssueTracking
            or ActionGroup.DeployControl
            or ActionGroup.ExternalComms;
    }

    /// <summary>
    /// Checks a catalogued action key string (e.g. <c>effect:deploy.prod</c>, <c>agent-action:deploy</c>,
    /// <c>tool:git_operations.write</c>). Returns <c>null</c> if the wire string is not an <see cref="ActionKey"/>.
    /// </summary>
    public static bool? IsRiskyActionKey(string? wireKey)
    {
        if (!ActionKey.TryParse(wireKey, out var key)) return null;
        return ActionCatalog.TryGet(key, out var descriptor) && descriptor is not null
            ? IsRiskyDescriptor(descriptor)
            : true; // unknown key in known namespace: fail closed
    }

    /// <summary>Inspects step JSON and returns every risky action identified from existing action-key metadata.</summary>
    public static IReadOnlyList<string> FindRiskyActions(
        string? stepJson,
        Func<string, string?, bool?>? callChangesLookup = null)
    {
        if (string.IsNullOrWhiteSpace(stepJson))
            return new[] { "unreadable_step" }; // fail closed

        try
        {
            using var doc = JsonDocument.Parse(stepJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new[] { "unreadable_step" };

            var risky = new List<string>();
            var stepReadOnly = root.TryGetProperty("read_only", out var ro) && ro.ValueKind == JsonValueKind.True;

            // 1. Inspect approval_policy.action_id when present.
            if (root.TryGetProperty("approval_policy", out var approval) && approval.ValueKind == JsonValueKind.Object
                && approval.TryGetProperty("action_id", out var aid) && aid.ValueKind == JsonValueKind.String
                && aid.GetString() is { Length: > 0 } actionId)
            {
                if (IsRiskyActionKey(actionId) != false)
                    risky.Add(actionId);
            }

            // 2. Inspect exact_calls.
            if (root.TryGetProperty("exact_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
            {
                foreach (var call in calls.EnumerateArray())
                {
                    if (call.ValueKind != JsonValueKind.Object) continue;
                    var type = call.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                    if (string.IsNullOrEmpty(type))
                    {
                        risky.Add("unknown_call");
                        continue;
                    }

                    switch (type)
                    {
                        case "verify_gate":
                        case "project_probe":
                        case "done_facts":
                        case "verify_refusal":
                            break;

                        case "file_issue":
                            risky.Add("file_issue");
                            break;

                        case "mcp_tool":
                            var tool = call.TryGetProperty("tool", out var mt) && mt.ValueKind == JsonValueKind.String ? mt.GetString() : "mcp_tool";
                            risky.Add($"mcp_tool:{tool}");
                            break;

                        case "hygiene_action":
                        {
                            var action = call.TryGetProperty("action", out var ha) && ha.ValueKind == JsonValueKind.String ? ha.GetString() : null;
                            var changes = callChangesLookup?.Invoke(type, action)
                                          ?? (action is not null ? !s_nonMutatingFallbackCalls.Contains((type, action)) : true);
                            if (changes) risky.Add($"{type}:{action ?? "unknown"}");
                            break;
                        }

                        case "git_action":
                        case "forge_action":
                        case "tracker_action":
                        {
                            var key = (call.TryGetProperty("action_key", out var ak) || call.TryGetProperty("action", out ak))
                                      && ak.ValueKind == JsonValueKind.String
                                ? ak.GetString()
                                : null;
                            var changes = LookupCallChanges(type, key, callChangesLookup);
                            if (changes) risky.Add(key ?? type);
                            break;
                        }

                        case "provider_turn":
                        {
                            if (stepReadOnly) break;

                            // Check skill against ActionCatalog (agent-action:<skill>).
                            if (call.TryGetProperty("skill", out var sk) && sk.ValueKind == JsonValueKind.String
                                && sk.GetString() is { Length: > 0 } skill)
                            {
                                var skillKey = new ActionKey(ActionNamespace.AgentAction, skill);
                                if (ActionCatalog.TryGet(skillKey, out var desc) && desc is not null && IsRiskyDescriptor(desc))
                                    risky.Add(skillKey.ToWire());
                            }

                            // Check allowed_tools for shell / external command / mutating git tools.
                            if (call.TryGetProperty("allowed_tools", out var tools) && tools.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var toolElem in tools.EnumerateArray())
                                {
                                    if (toolElem.ValueKind != JsonValueKind.String) continue;
                                    var toolName = toolElem.GetString();
                                    if (string.IsNullOrWhiteSpace(toolName)) continue;
                                    if (IsRiskyTool(toolName))
                                        risky.Add($"tool:{toolName}");
                                }
                            }
                            break;
                        }

                        default:
                            // Unknown call type: fail closed.
                            risky.Add(type);
                            break;
                    }
                }
            }

            return risky.Distinct(StringComparer.Ordinal).ToList();
        }
        catch (JsonException)
        {
            return new[] { "unreadable_step" }; // fail closed
        }
    }

    private static bool LookupCallChanges(string type, string? key, Func<string, string?, bool?>? lookup)
    {
        if (lookup is not null && lookup(type, key) is { } known)
            return known;

        if (key is not null)
        {
            if (IsRiskyActionKey(key) is { } catalogResult)
                return catalogResult;
            if (s_nonMutatingFallbackCalls.Contains((type, key)))
                return false;
        }

        // Fail closed: unknown or unmapped git/forge/tracker call is treated as changing something.
        return true;
    }

    private static bool IsRiskyTool(string toolName)
    {
        if (s_safeTools.Contains(toolName)) return false;

        // Check ActionCatalog tool:<name> when catalogued.
        var key = new ActionKey(ActionNamespace.Tool, toolName);
        if (ActionCatalog.TryGet(key, out var desc) && desc is not null)
            return IsRiskyDescriptor(desc);

        // Fail closed for bash / shell / unknown tools.
        return true;
    }
}
