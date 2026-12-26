using System.Text.Json;
using System.Text.Json.Serialization;
using Tamma.Core.Actions;

namespace Tamma.Activities.BrainCell;

/// <summary>Outcome of evaluating whether a step's actions are safe to repeat or already proved done.</summary>
public enum RiskyRetryVerdict
{
    /// <summary>The step has no risky / outside-effect action and may be retried without an external check.</summary>
    SafeToRetry,

    /// <summary>A successful Desktop check proved every risky action did NOT happen (<c>not_applied</c>).</summary>
    VerifiedNotApplied,

    /// <summary>A successful Desktop check proved every risky action ALREADY happened (<c>already_applied</c>) with valid proof.</summary>
    AlreadyApplied,

    /// <summary>The step has risky action(s) that must be checked on Desktop before any repeat or continuation.</summary>
    NeedsCheck,

    /// <summary>Check failed, was incomplete/contradictory, lacked valid proof, or reported <c>unknown</c>: never repeat blindly.</summary>
    CannotVerify,
}

/// <summary>One ordered external action the cell asks Desktop to inspect in a <c>check_effect</c> decision.</summary>
public sealed record EffectCheckAction(
    [property: JsonPropertyName("action_id")] string ActionId,
    [property: JsonPropertyName("action_key")] string ActionKey,
    [property: JsonPropertyName("check_kind")] string CheckKind);

/// <summary>
/// Structured proof of an already-applied external action returned inside <c>effect_check_result.actions[].proof</c>.
/// Texts and filesystem paths never belong here — only opaque identifiers, refs, numbers, and commit/tree hashes.
/// </summary>
public sealed class EffectCheckProof
{
    [JsonPropertyName("commit_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CommitId { get; init; }

    [JsonPropertyName("parent_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ParentId { get; init; }

    [JsonPropertyName("tree_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TreeId { get; init; }

    [JsonPropertyName("remote_ref")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RemoteRef { get; init; }

    [JsonPropertyName("pr_number")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? PrNumber { get; init; }

    [JsonPropertyName("repository")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Repository { get; init; }

    [JsonPropertyName("base_ref")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BaseRef { get; init; }

    [JsonPropertyName("head_ref")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HeadRef { get; init; }

    [JsonPropertyName("id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; init; }
}

/// <summary>Per-action result inside <see cref="EffectCheckResult"/>.</summary>
public sealed class EffectCheckActionResult
{
    [JsonPropertyName("action_id")] public required string ActionId { get; init; }
    [JsonPropertyName("effect_status")] public required string EffectStatus { get; init; }

    [JsonPropertyName("proof")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EffectCheckProof? Proof { get; init; }
}

/// <summary>
/// Dedicated response payload sent by Desktop to answer a <c>check_effect</c> decision (NOT a step receipt).
/// Only <c>status == "succeeded"</c> can prove <c>not_applied</c> or <c>already_applied</c>.
/// </summary>
public sealed class EffectCheckResult
{
    [JsonPropertyName("status")] public required string Status { get; init; }
    [JsonPropertyName("actions")] public List<EffectCheckActionResult> Actions { get; init; } = new();
}

/// <param name="Verdict">Whether repeating the step is allowed, proved done, needs a check, or cannot be verified.</param>
/// <param name="IsRisky">True when the step includes any action with an outside effect.</param>
/// <param name="Actions">Ordered risky actions to inspect.</param>
/// <param name="ReasonCode">Closed wait/stop reason when not safe to repeat; null when safe.</param>
public sealed record RiskyRetryDecision(
    RiskyRetryVerdict Verdict,
    bool IsRisky,
    IReadOnlyList<EffectCheckAction> Actions,
    string? ReasonCode)
{
    public bool MayRetry => Verdict is RiskyRetryVerdict.SafeToRetry or RiskyRetryVerdict.VerifiedNotApplied;
    public IReadOnlyList<string> RiskyActions => Actions.Select(a => a.ActionKey).ToList();
    public string? CheckKind => Actions.FirstOrDefault()?.CheckKind;
}

/// <summary>
/// Enforces risky-action protection purely from existing action key metadata (<see cref="ActionCatalog"/> and the
/// step's <c>exact_calls</c> / <c>allowed_tools</c> / <c>read_only</c> / <c>approval_policy</c>) — never from a
/// hard-coded list of flows. A risky action is repeated ONLY after a successful <c>effect_check_result</c> proves
/// every action is <c>not_applied</c>; <c>already_applied</c> requires valid structured proof for every action.
/// </summary>
public static class RiskyActionRetryGuard
{
    public const string EffectNotApplied = "not_applied";
    public const string EffectAlreadyApplied = "already_applied";
    public const string EffectUnknown = "unknown";

    public const string StatusSucceeded = "succeeded";
    public const string StatusFailed = "failed";

    public const string CheckCommit = "commit";
    public const string CheckPush = "push";
    public const string CheckPullRequest = "pull_request";
    public const string CheckMerge = "merge";
    public const string CheckIssue = "issue";
    public const string CheckComment = "comment";
    public const string CheckDeploy = "deploy";
    public const string CheckExternal = "external";

    public static bool IsValidEffectStatus(string? status)
        => status is EffectNotApplied or EffectAlreadyApplied or EffectUnknown;

    public static bool IsValidCheckKind(string? kind)
        => kind is CheckCommit or CheckPush or CheckPullRequest or CheckMerge or CheckIssue or CheckComment or CheckDeploy or CheckExternal;

    public static string ClassifySingleActionKind(string actionKey)
    {
        var k = actionKey.ToLowerInvariant();
        if (k.Contains("merge", StringComparison.Ordinal)) return CheckMerge;
        if (k.Contains("pull_request", StringComparison.Ordinal) || k.Contains("open_pr", StringComparison.Ordinal) || k.EndsWith(".pr", StringComparison.Ordinal))
            return CheckPullRequest;
        if (k.Contains("push", StringComparison.Ordinal)) return CheckPush;
        if (k.Contains("commit", StringComparison.Ordinal)) return CheckCommit;
        if (k.Contains("comment", StringComparison.Ordinal)) return CheckComment;
        if (k.Contains("issue", StringComparison.Ordinal) || k.Contains("label", StringComparison.Ordinal) || k.Contains("tracker", StringComparison.Ordinal))
            return CheckIssue;
        if (k.Contains("deploy", StringComparison.Ordinal) || k.Contains("release", StringComparison.Ordinal))
            return CheckDeploy;
        return CheckExternal;
    }

    public static string ClassifyCheckKind(IReadOnlyList<string> riskyActions)
        => riskyActions.Count == 0 ? CheckExternal : ClassifySingleActionKind(riskyActions[0]);

    /// <summary>
    /// Extracts the ordered list of risky actions from a step JSON payload so the cell can send an exact
    /// <c>check_effect.actions[]</c> list (<c>{action_id, action_key, check_kind}</c>).
    /// </summary>
    public static IReadOnlyList<EffectCheckAction> BuildCheckActions(
        string? stepJson,
        Func<string, string?, bool?>? callChangesLookup = null)
    {
        var keys = FindRiskyActions(stepJson, callChangesLookup);
        if (keys.Count == 0) return Array.Empty<EffectCheckAction>();
        var list = new List<EffectCheckAction>(keys.Count);
        for (var i = 0; i < keys.Count; i++)
            list.Add(new EffectCheckAction($"action-{i}", keys[i], ClassifySingleActionKind(keys[i])));
        return list;
    }

    /// <summary>
    /// Evaluates whether a step has risky actions that require a Desktop <c>check_effect</c> before any repeat.
    /// Raw step receipts never satisfy a risky-action proof on their own unless an explicit
    /// <see cref="EvaluateEffectCheckResult"/> already succeeded — except an explicit <c>already_applied</c> or
    /// <c>unknown</c> on a legacy/direct receipt is STILL never repeated blindly.
    /// </summary>
    public static RiskyRetryDecision Evaluate(
        string? stepJson,
        string? receiptJson,
        Func<string, string?, bool?>? callChangesLookup = null)
    {
        var actions = BuildCheckActions(stepJson, callChangesLookup);
        if (actions.Count == 0)
            return new RiskyRetryDecision(RiskyRetryVerdict.SafeToRetry, IsRisky: false, actions, null);

        // Fail-closed: a step receipt NEVER proves not_applied (only a successful effect_check_result can).
        // If a receipt itself reports already_applied or unknown, refuse automatic repeat immediately;
        // otherwise require a Desktop check_effect first.
        var receiptEffect = ReadEffectStatus(receiptJson);
        return receiptEffect switch
        {
            EffectAlreadyApplied => new RiskyRetryDecision(RiskyRetryVerdict.CannotVerify, IsRisky: true, actions, StepErrorClassifier.ActionAlreadyApplied),
            EffectUnknown => new RiskyRetryDecision(RiskyRetryVerdict.CannotVerify, IsRisky: true, actions, StepErrorClassifier.RiskyActionUnverified),
            _ => new RiskyRetryDecision(RiskyRetryVerdict.NeedsCheck, IsRisky: true, actions, StepErrorClassifier.RiskyActionUnverified),
        };
    }

    /// <summary>
    /// Validates a Desktop <c>effect_check_result</c> against the exact ordered <paramref name="expectedActions"/>
    /// requested by <c>check_effect</c>.
    /// - Only <c>status == "succeeded"</c> can prove <c>not_applied</c> or <c>already_applied</c>.
    /// - Every expected <c>action_id</c> must appear exactly once (incomplete, unknown, or duplicate -> <c>CannotVerify</c>).
    /// - Contradictory statuses (mix of <c>already_applied</c> and <c>not_applied</c>) -> <c>CannotVerify</c>.
    /// - Every <c>already_applied</c> action must carry valid structured <c>proof</c> for its <c>check_kind</c>
    ///   with no free-text sentences or filesystem paths.
    /// </summary>
    public static RiskyRetryDecision EvaluateEffectCheckResult(
        IReadOnlyList<EffectCheckAction> expectedActions,
        EffectCheckResult? result)
    {
        if (expectedActions.Count == 0)
            return new RiskyRetryDecision(RiskyRetryVerdict.SafeToRetry, IsRisky: false, expectedActions, null);

        if (result is null || !string.Equals(result.Status, StatusSucceeded, StringComparison.Ordinal) || result.Actions is not { Count: > 0 })
            return new RiskyRetryDecision(RiskyRetryVerdict.CannotVerify, IsRisky: true, expectedActions, StepErrorClassifier.RiskyActionUnverified);

        var expectedById = expectedActions.ToDictionary(a => a.ActionId, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var allNotApplied = true;
        var allAlreadyAppliedWithProof = true;

        foreach (var item in result.Actions)
        {
            if (item is null || string.IsNullOrEmpty(item.ActionId) || !expectedById.TryGetValue(item.ActionId, out var expected))
                return new RiskyRetryDecision(RiskyRetryVerdict.CannotVerify, IsRisky: true, expectedActions, StepErrorClassifier.RiskyActionUnverified);
            if (!seen.Add(item.ActionId))
                return new RiskyRetryDecision(RiskyRetryVerdict.CannotVerify, IsRisky: true, expectedActions, StepErrorClassifier.RiskyActionUnverified);
            if (!IsValidEffectStatus(item.EffectStatus))
                return new RiskyRetryDecision(RiskyRetryVerdict.CannotVerify, IsRisky: true, expectedActions, StepErrorClassifier.RiskyActionUnverified);

            if (item.EffectStatus == EffectNotApplied)
            {
                allAlreadyAppliedWithProof = false;
            }
            else if (item.EffectStatus == EffectAlreadyApplied)
            {
                allNotApplied = false;
                if (!IsValidProof(expected.CheckKind, item.Proof))
                    return new RiskyRetryDecision(RiskyRetryVerdict.CannotVerify, IsRisky: true, expectedActions, StepErrorClassifier.RiskyActionUnverified);
            }
            else
            {
                return new RiskyRetryDecision(RiskyRetryVerdict.CannotVerify, IsRisky: true, expectedActions, StepErrorClassifier.RiskyActionUnverified);
            }
        }

        // Every expected action must be answered.
        if (seen.Count != expectedActions.Count)
            return new RiskyRetryDecision(RiskyRetryVerdict.CannotVerify, IsRisky: true, expectedActions, StepErrorClassifier.RiskyActionUnverified);

        if (allNotApplied)
            return new RiskyRetryDecision(RiskyRetryVerdict.VerifiedNotApplied, IsRisky: true, expectedActions, null);

        if (allAlreadyAppliedWithProof)
            return new RiskyRetryDecision(RiskyRetryVerdict.AlreadyApplied, IsRisky: true, expectedActions, StepErrorClassifier.ActionAlreadyApplied);

        // Contradictory mix of already_applied and not_applied -> unknown, never repeat blindly.
        return new RiskyRetryDecision(RiskyRetryVerdict.CannotVerify, IsRisky: true, expectedActions, StepErrorClassifier.RiskyActionUnverified);
    }

    /// <summary>Validates structured proof fields per <c>check_kind</c> (no paths, no free text).</summary>
    public static bool IsValidProof(string checkKind, EffectCheckProof? proof)
    {
        if (proof is null) return false;
        return checkKind switch
        {
            CheckCommit => IsSafeCommitHash(proof.CommitId) && IsSafeCommitHash(proof.ParentId) && IsSafeCommitHash(proof.TreeId),
            CheckPush => IsSafeRef(proof.RemoteRef) && IsSafeCommitHash(proof.CommitId),
            CheckPullRequest => proof.PrNumber is > 0
                && IsSafeRepo(proof.Repository)
                && IsSafeRef(proof.BaseRef)
                && IsSafeRef(proof.HeadRef)
                && IsSafeCommitHash(proof.CommitId),
            CheckMerge or CheckIssue or CheckComment or CheckDeploy or CheckExternal => IsSafeOpaqueId(proof.Id),
            _ => false,
        };
    }

    private static bool IsSafeCommitHash(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length is < 7 or > 64) return false;
        foreach (var ch in value)
        {
            var hex = (ch is >= '0' and <= '9') || (ch is >= 'a' and <= 'f') || (ch is >= 'A' and <= 'F');
            if (!hex) return false;
        }
        return true;
    }

    private static bool IsSafeRef(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 200) return false;
        if (value.StartsWith('/') || value.Contains("..", StringComparison.Ordinal) || value.Contains('\\')) return false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch)) return false;
        }
        return true;
    }

    private static bool IsSafeRepo(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 200) return false;
        var slash = value.IndexOf('/');
        if (slash <= 0 || slash == value.Length - 1 || value.Contains('\\') || value.Contains("..", StringComparison.Ordinal))
            return false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch)) return false;
        }
        return true;
    }

    private static bool IsSafeOpaqueId(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 128) return false;
        if (value.Contains('/') || value.Contains('\\') || value.Contains("..", StringComparison.Ordinal)) return false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch)) return false;
        }
        return true;
    }

    /// <summary>Reads a valid closed <c>effect_status</c> from receipt JSON, or null if absent/invalid.</summary>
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

    private static IReadOnlyList<string> FindRiskyActions(string? stepJson, Func<string, string?, bool?>? callChangesLookup)
    {
        var risky = new List<string>();
        if (string.IsNullOrWhiteSpace(stepJson))
            return risky;

        try
        {
            using var doc = JsonDocument.Parse(stepJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return risky;

            var readOnly = root.TryGetProperty("read_only", out var ro) && ro.ValueKind == JsonValueKind.True;

            // 1. Exact calls on the step (catalog flows: call + after, coded flows with exact_calls).
            if (root.TryGetProperty("exact_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
            {
                foreach (var call in calls.EnumerateArray())
                {
                    if (call.ValueKind != JsonValueKind.Object) continue;
                    var type = ReadString(call, "type");
                    var key = ReadString(call, "key");
                    if (type is null) continue;

                    if (type == "verify_gate") continue;

                    bool? changes = key is not null ? callChangesLookup?.Invoke(type, key) : null;
                    if (changes == false) continue;

                    if (changes == true || IsActionKeyRisky(key ?? type))
                        risky.Add(key ?? type);
                }
            }

            // 2. Step-level action_key or approval_policy.action_key.
            var stepActionKey = ReadString(root, "action_key");
            if (stepActionKey is not null && IsActionKeyRisky(stepActionKey))
                risky.Add(stepActionKey);

            if (root.TryGetProperty("approval_policy", out var ap) && ap.ValueKind == JsonValueKind.Object)
            {
                var apKey = ReadString(ap, "action_key");
                if (apKey is not null && IsActionKeyRisky(apKey))
                    risky.Add(apKey);
            }

            // 3. Allowed tools on non-read-only steps (only external/shell/mutating tools).
            if (!readOnly && root.TryGetProperty("allowed_tools", out var tools) && tools.ValueKind == JsonValueKind.Array)
            {
                foreach (var tool in tools.EnumerateArray())
                {
                    if (tool.ValueKind != JsonValueKind.String) continue;
                    var name = tool.GetString();
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (IsExternalOrMutatingTool(name))
                        risky.Add($"tool:{name}");
                }
            }
        }
        catch (JsonException)
        {
            risky.Add("unreadable_step");
        }

        return risky.Distinct(StringComparer.Ordinal).ToList();
    }

    public static bool IsActionKeyRisky(string? actionKey)
    {
        if (string.IsNullOrWhiteSpace(actionKey)) return false;

        if (ActionKey.TryParse(actionKey, out var parsed)
            && ActionCatalog.TryGet(parsed, out var entry) && entry is not null)
            return entry.Risk != ActionRisk.ReadOnly;

        var lowered = actionKey.ToLowerInvariant();
        if (lowered is "read" or "grep" or "glob" or "ls" or "find" or "search" or "status" or "diff" or "log"
            || lowered.StartsWith("read_", StringComparison.Ordinal)
            || lowered.StartsWith("list_", StringComparison.Ordinal)
            || lowered.StartsWith("get_", StringComparison.Ordinal)
            || lowered.StartsWith("fetch_", StringComparison.Ordinal)
            || lowered.StartsWith("check_", StringComparison.Ordinal))
            return false;

        return true;
    }

    private static bool IsExternalOrMutatingTool(string toolName)
    {
        var t = toolName.ToLowerInvariant();
        if (t is "read" or "grep" or "glob" or "ls" or "find" or "list" or "search" or "view")
            return false;
        if (t is "edit" or "write" or "create" or "delete" or "patch" or "multiedit" or "notebookedit")
            return false;
        return t.Contains("git", StringComparison.Ordinal)
            || t.Contains("gh", StringComparison.Ordinal)
            || t.Contains("push", StringComparison.Ordinal)
            || t.Contains("commit", StringComparison.Ordinal)
            || t.Contains("merge", StringComparison.Ordinal)
            || t.Contains("deploy", StringComparison.Ordinal)
            || t.Contains("publish", StringComparison.Ordinal)
            || t.Contains("issue", StringComparison.Ordinal)
            || t.Contains("comment", StringComparison.Ordinal)
            || t.Contains("pr", StringComparison.Ordinal)
            || t.StartsWith("mcp:", StringComparison.Ordinal)
            || t.StartsWith("mcp_", StringComparison.Ordinal)
            || t.Contains("http", StringComparison.Ordinal)
            || t.Contains("webhook", StringComparison.Ordinal);
    }

    private static string? ReadString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()?.Trim() is { Length: > 0 } s ? s : null
            : null;
}
