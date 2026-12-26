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

    /// <summary>A successful Desktop check proved every risky action ALREADY happened (<c>already_applied</c>) with exact proof.</summary>
    AlreadyApplied,

    /// <summary>The step has risky action(s) that must be checked on Desktop before any repeat or continuation.</summary>
    NeedsCheck,

    /// <summary>Check failed or reported <c>unknown</c> without contradiction: never repeat blindly.</summary>
    CannotVerify,

    /// <summary>Check answer was contradictory, malformed, mismatched fixed targets/head SHA, or contradicted prior receipt: must go straight to a person, never repeat.</summary>
    Contradictory,
}

/// <summary>Fixed identity of the intended external operation carried in <c>check_effect.actions[].target</c>.</summary>
public sealed record EffectCheckTarget
{
    [JsonPropertyName("repository")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Repository { get; init; }

    [JsonPropertyName("remote_ref")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RemoteRef { get; init; }

    [JsonPropertyName("base_ref")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BaseRef { get; init; }

    [JsonPropertyName("head_ref")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HeadRef { get; init; }

    [JsonPropertyName("expected_parent_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedParentId { get; init; }

    [JsonPropertyName("expected_tree_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedTreeId { get; init; }

    [JsonPropertyName("expected_head_sha")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedHeadSha { get; init; }

    [JsonPropertyName("pr_number")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? PrNumber { get; init; }

    [JsonPropertyName("issue_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? IssueId { get; init; }

    [JsonPropertyName("comment_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CommentId { get; init; }

    [JsonPropertyName("environment")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Environment { get; init; }

    [JsonIgnore]
    public bool IsEmpty => Repository is null && RemoteRef is null && BaseRef is null && HeadRef is null
        && ExpectedParentId is null && ExpectedTreeId is null && ExpectedHeadSha is null && PrNumber is null && IssueId is null
        && CommentId is null && Environment is null;
}

/// <summary>
/// One ordered external action the cell asks Desktop to inspect in a <c>check_effect</c> decision.
/// Duplicate actions keep their own <see cref="CallIndex"/> and <see cref="ActionId"/> (never collapsed).
/// For <c>after_calls</c> entries, <see cref="ReceiptCallIndex"/> holds the 0-based index matching
/// <c>StepReceipt.calls[].id</c> (<c>"call-0"</c>, <c>"call-1"</c>, ...).
/// </summary>
public sealed record EffectCheckAction(
    [property: JsonPropertyName("action_id")] string ActionId,
    [property: JsonPropertyName("call_index")] int CallIndex,
    [property: JsonPropertyName("action_key")] string ActionKey,
    [property: JsonPropertyName("check_kind")] string CheckKind,
    [property: JsonPropertyName("target"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EffectCheckTarget? Target = null,
    [property: JsonPropertyName("receipt_call_index"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ReceiptCallIndex = null);

/// <summary>
/// Structured proof of an already-applied external action returned inside <c>effect_check_result.actions[].proof</c>.
/// Texts and filesystem paths never belong here — only opaque identifiers, refs, numbers, and full commit/tree SHAs.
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

    [JsonPropertyName("repository")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Repository { get; init; }

    [JsonPropertyName("remote_ref")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RemoteRef { get; init; }

    [JsonPropertyName("head_sha")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HeadSha { get; init; }

    [JsonPropertyName("pr_number")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? PrNumber { get; init; }

    [JsonPropertyName("base_ref")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BaseRef { get; init; }

    [JsonPropertyName("head_ref")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HeadRef { get; init; }

    [JsonPropertyName("merge_commit_sha")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MergeCommitSha { get; init; }

    [JsonPropertyName("issue_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? IssueId { get; init; }

    [JsonPropertyName("comment_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CommentId { get; init; }

    [JsonPropertyName("environment")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Environment { get; init; }

    [JsonPropertyName("deployment_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeploymentId { get; init; }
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
/// <param name="Actions">Ordered risky actions to inspect (preserving call indices and duplicates).</param>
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
/// Enforces risky-action protection from the real wire <c>InternalStep</c> shape (<c>exact_calls</c> written by
/// <c>ExactCall</c>'s JSON converter, plus step-level <c>action_key</c> / <c>approval_policy</c> / <c>read_only</c>)
/// and <see cref="ActionCatalog"/> metadata. Never collapses duplicate calls, never trusts <c>not_applied</c> when
/// contradicting proof is attached or the original receipt already reported the action done, and never accepts
/// <c>external</c> as proved <c>already_applied</c>.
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
    /// Extracts the ordered list of risky actions from the wire <c>InternalStep</c> JSON produced by
    /// <c>BrainCellWire.Serialize</c>, keeping every call with its exact <c>call_index</c> and target identity
    /// (never deduplicating repeated calls).
    /// </summary>
    public static IReadOnlyList<EffectCheckAction> BuildCheckActions(
        string? stepJson,
        Func<string, string?, bool?>? callChangesLookup = null)
    {
        var actions = new List<EffectCheckAction>();
        if (string.IsNullOrWhiteSpace(stepJson))
            return actions;

        try
        {
            using var doc = JsonDocument.Parse(stepJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return actions;

            var readOnly = root.TryGetProperty("read_only", out var ro) && ro.ValueKind == JsonValueKind.True;
            var stageId = ReadString(root, "stage_id");
            var hasExactCalls = false;
            int? afterCallsCount = root.TryGetProperty("after_calls", out var acProp)
                && acProp.ValueKind == JsonValueKind.Number && acProp.TryGetInt32(out var ac) && ac > 0
                ? ac
                : null;

            // 1. Real wire exact_calls shape (BrainCellDtos.cs ExactCallConverter):
            //    - git_action:     { type: "git_action", action_key, base_ref?, params? }
            //    - tracker_action: { type: "tracker_action", action, params? }
            //    - forge_action:   { type: "forge_action", action, params? }
            //    - file_issue:     { type: "file_issue", kind, ... }
            //    - hygiene_action: { type: "hygiene_action", action }
            //    - mcp_tool:       { type: "mcp_tool", server, tool }
            //    - provider_turn:  { type: "provider_turn", allowed_tools: [...] }
            //    - verify_gate / project_probe / done_facts / verify_refusal: read-only, skipped.
            if (root.TryGetProperty("exact_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
            {
                var totalExactCalls = calls.GetArrayLength();
                var afterStart = afterCallsCount is { } k && k <= totalExactCalls ? totalExactCalls - k : (int?)null;
                int? RelativeReceiptIndex(int exactIdx)
                    => afterStart is { } start && exactIdx >= start ? exactIdx - start : null;

                var callIndex = 0;
                foreach (var call in calls.EnumerateArray())
                {
                    var idx = callIndex++;
                    if (call.ValueKind != JsonValueKind.Object) continue;
                    hasExactCalls = true;
                    var type = ReadString(call, "type");
                    if (type is null) continue;
                    var receiptIdx = RelativeReceiptIndex(idx);

                    switch (type)
                    {
                        case "verify_gate":
                        case "project_probe":
                        case "done_facts":
                        case "verify_refusal":
                            continue;

                        case "provider_turn":
                        {
                            if (call.TryGetProperty("allowed_tools", out var tools) && tools.ValueKind == JsonValueKind.Array)
                            {
                                var toolIdx = 0;
                                foreach (var tool in tools.EnumerateArray())
                                {
                                    if (tool.ValueKind != JsonValueKind.String) continue;
                                    var name = tool.GetString()?.Trim();
                                    if (string.IsNullOrEmpty(name) || !IsExternalOrMutatingTool(name)) continue;
                                    var key = $"tool:{name}";
                                    actions.Add(new EffectCheckAction(
                                        $"call-{idx}-tool-{toolIdx++}",
                                        idx,
                                        key,
                                        ClassifySingleActionKind(name)));
                                }
                            }
                            continue;
                        }

                        case "git_action":
                        {
                            var actionKey = ReadString(call, "action_key") ?? ReadString(call, "key");
                            if (actionKey is null) continue;
                            var changes = callChangesLookup?.Invoke(type, actionKey);
                            if (changes == false) continue;
                            if (changes == true || IsActionKeyRisky(actionKey))
                            {
                                actions.Add(new EffectCheckAction(
                                    $"call-{idx}",
                                    idx,
                                    actionKey,
                                    ClassifySingleActionKind(actionKey),
                                    ExtractTarget(call),
                                    receiptIdx));
                            }
                            continue;
                        }

                        case "tracker_action":
                        case "forge_action":
                        {
                            var actionKey = ReadString(call, "action") ?? ReadString(call, "action_key") ?? ReadString(call, "key");
                            if (actionKey is null) continue;
                            var changes = callChangesLookup?.Invoke(type, actionKey);
                            if (changes == false) continue;
                            if (changes == true || IsActionKeyRisky(actionKey))
                            {
                                actions.Add(new EffectCheckAction(
                                    $"call-{idx}",
                                    idx,
                                    actionKey,
                                    ClassifySingleActionKind(actionKey),
                                    ExtractTarget(call),
                                    receiptIdx));
                            }
                            continue;
                        }

                        case "file_issue":
                        {
                            actions.Add(new EffectCheckAction(
                                $"call-{idx}",
                                idx,
                                "file_issue",
                                CheckIssue,
                                ExtractTarget(call),
                                receiptIdx));
                            continue;
                        }

                        case "hygiene_action":
                        {
                            var actionKey = ReadString(call, "action") ?? "hygiene_action";
                            var changes = callChangesLookup?.Invoke(type, actionKey);
                            if (changes == false) continue;
                            if (changes == true || IsActionKeyRisky(actionKey))
                            {
                                actions.Add(new EffectCheckAction(
                                    $"call-{idx}",
                                    idx,
                                    actionKey,
                                    ClassifySingleActionKind(actionKey),
                                    ExtractTarget(call),
                                    receiptIdx));
                            }
                            continue;
                        }

                        case "mcp_tool":
                        {
                            var server = ReadString(call, "server") ?? "mcp";
                            var tool = ReadString(call, "tool") ?? "tool";
                            actions.Add(new EffectCheckAction(
                                $"call-{idx}",
                                idx,
                                $"mcp:{server}:{tool}",
                                CheckExternal,
                                ReceiptCallIndex: receiptIdx));
                            continue;
                        }

                        default:
                        {
                            var key = ReadString(call, "action_key") ?? ReadString(call, "action") ?? ReadString(call, "key") ?? type;
                            var changes = callChangesLookup?.Invoke(type, key);
                            if (changes == false) continue;
                            if (changes == true || IsActionKeyRisky(key))
                            {
                                actions.Add(new EffectCheckAction(
                                    $"call-{idx}",
                                    idx,
                                    key,
                                    ClassifySingleActionKind(key),
                                    ExtractTarget(call),
                                    receiptIdx));
                            }
                            continue;
                        }
                    }
                }
            }

            // 1b. Desktop stage-name-dispatched mutating handlers (SafeStepRetryPolicy.ExcludedStageNames):
            //     triage.mark / triage.unmark / labels.write / split.create mutate tracker state even with empty exact_calls;
            //     sync mutates git branch state even on provider_turn.
            if (stageId is not null && SafeStepRetryPolicy.ExcludedStageNames.Contains(stageId)
                && !actions.Any(a => string.Equals(a.ActionKey, stageId, StringComparison.OrdinalIgnoreCase)))
            {
                var checkKind = string.Equals(stageId, "sync", StringComparison.Ordinal) ? CheckCommit : CheckIssue;
                actions.Add(new EffectCheckAction(
                    $"stage-{stageId}",
                    -1,
                    stageId,
                    checkKind));
            }

            // 2. Step-level action_key / approval_policy.action_key when not already represented by exact_calls.
            var stepActionKey = ReadString(root, "action_key");
            if (stepActionKey is not null && IsActionKeyRisky(stepActionKey)
                && !actions.Any(a => string.Equals(a.ActionKey, stepActionKey, StringComparison.OrdinalIgnoreCase)))
            {
                actions.Add(new EffectCheckAction(
                    $"step-action-{actions.Count}",
                    -1,
                    stepActionKey,
                    ClassifySingleActionKind(stepActionKey)));
            }

            if (root.TryGetProperty("approval_policy", out var ap) && ap.ValueKind == JsonValueKind.Object)
            {
                var apKey = ReadString(ap, "action_key");
                if (apKey is not null && IsActionKeyRisky(apKey)
                    && !actions.Any(a => string.Equals(a.ActionKey, apKey, StringComparison.OrdinalIgnoreCase)))
                {
                    actions.Add(new EffectCheckAction(
                        $"approval-action-{actions.Count}",
                        -1,
                        apKey,
                        ClassifySingleActionKind(apKey)));
                }
            }

            // 3. Fallback: top-level allowed_tools (if present without exact_calls).
            if (!hasExactCalls && root.TryGetProperty("allowed_tools", out var topTools) && topTools.ValueKind == JsonValueKind.Array)
            {
                var toolIdx = 0;
                foreach (var tool in topTools.EnumerateArray())
                {
                    if (tool.ValueKind != JsonValueKind.String) continue;
                    var name = tool.GetString()?.Trim();
                    if (string.IsNullOrEmpty(name) || !IsExternalOrMutatingTool(name)) continue;
                    actions.Add(new EffectCheckAction(
                        $"tool-{toolIdx++}",
                        -1,
                        $"tool:{name}",
                        ClassifySingleActionKind(name)));
                }
            }
        }
        catch (JsonException)
        {
            actions.Add(new EffectCheckAction("unreadable-0", -1, "unreadable_step", CheckExternal));
        }

        return actions;
    }

    /// <summary>
    /// Evaluates whether a step has risky actions that require a Desktop <c>check_effect</c> before any repeat.
    /// Raw step receipts never prove <c>not_applied</c>; if the receipt already reported the action done, repeating
    /// is refused immediately.
    /// </summary>
    public static RiskyRetryDecision Evaluate(
        string? stepJson,
        string? receiptJson,
        Func<string, string?, bool?>? callChangesLookup = null)
    {
        var actions = BuildCheckActions(stepJson, callChangesLookup);
        if (actions.Count == 0)
            return new RiskyRetryDecision(RiskyRetryVerdict.SafeToRetry, IsRisky: false, actions, null);

        if (ReceiptReportedActionDone(receiptJson, actions))
            return new RiskyRetryDecision(RiskyRetryVerdict.CannotVerify, IsRisky: true, actions, StepErrorClassifier.ActionAlreadyApplied);

        return new RiskyRetryDecision(RiskyRetryVerdict.NeedsCheck, IsRisky: true, actions, StepErrorClassifier.RiskyActionUnverified);
    }

    /// <summary>
    /// Validates a Desktop <c>effect_check_result</c> against the exact ordered <paramref name="expectedActions"/>
    /// requested by <c>check_effect</c> (and optional <paramref name="originalReceiptJson"/>).
    /// - Only <c>status == "succeeded"</c> can prove <c>not_applied</c> or <c>already_applied</c>.
    /// - Every expected <c>action_id</c> must appear exactly once.
    /// - <c>not_applied</c> is rejected (counts as <c>unknown</c>) if contradicting <c>proof</c> is attached OR
    ///   if the original receipt already reported the action as <c>done</c>.
    /// - <c>already_applied</c> requires exact proof matching the <c>check_kind</c> and <c>target</c>; <c>external</c>
    ///   can NEVER prove success and always counts as <c>unknown</c>.
    /// - Contradictory mix of <c>already_applied</c> and <c>not_applied</c> counts as <c>unknown</c>.
    /// </summary>
    public static RiskyRetryDecision EvaluateEffectCheckResult(
        IReadOnlyList<EffectCheckAction> expectedActions,
        EffectCheckResult? result,
        string? originalReceiptJson = null)
    {
        if (expectedActions.Count == 0)
            return new RiskyRetryDecision(RiskyRetryVerdict.SafeToRetry, IsRisky: false, expectedActions, null);

        if (result is null || !string.Equals(result.Status, StatusSucceeded, StringComparison.Ordinal))
            return new RiskyRetryDecision(RiskyRetryVerdict.CannotVerify, IsRisky: true, expectedActions, StepErrorClassifier.RiskyActionUnverified);

        if (result.Actions is not { Count: > 0 })
            return new RiskyRetryDecision(RiskyRetryVerdict.Contradictory, IsRisky: true, expectedActions, StepErrorClassifier.RiskyActionUnverified);

        var expectedById = expectedActions.ToDictionary(a => a.ActionId, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var receiptAlreadyDone = ReceiptReportedActionDone(originalReceiptJson, expectedActions);

        var allNotApplied = true;
        var allAlreadyAppliedWithProof = true;
        var sawNotApplied = false;
        var sawAlreadyApplied = false;
        var sawUnknown = false;

        foreach (var item in result.Actions)
        {
            if (item is null || string.IsNullOrEmpty(item.ActionId) || !expectedById.TryGetValue(item.ActionId, out var expected))
                return new RiskyRetryDecision(RiskyRetryVerdict.Contradictory, IsRisky: true, expectedActions, StepErrorClassifier.RiskyActionUnverified);
            if (!seen.Add(item.ActionId))
                return new RiskyRetryDecision(RiskyRetryVerdict.Contradictory, IsRisky: true, expectedActions, StepErrorClassifier.RiskyActionUnverified);
            if (!IsValidEffectStatus(item.EffectStatus))
                return new RiskyRetryDecision(RiskyRetryVerdict.Contradictory, IsRisky: true, expectedActions, StepErrorClassifier.RiskyActionUnverified);

            if (item.EffectStatus == EffectNotApplied)
            {
                sawNotApplied = true;
                // Contradiction: not_applied with proof attached OR when the original receipt already reported the action done.
                if (item.Proof is not null || receiptAlreadyDone || ReceiptReportedCallDone(originalReceiptJson, expected))
                    return new RiskyRetryDecision(RiskyRetryVerdict.Contradictory, IsRisky: true, expectedActions, StepErrorClassifier.RiskyActionUnverified);
                allAlreadyAppliedWithProof = false;
            }
            else if (item.EffectStatus == EffectAlreadyApplied)
            {
                sawAlreadyApplied = true;
                allNotApplied = false;
                if (!IsValidProof(expected, item.Proof))
                    return new RiskyRetryDecision(RiskyRetryVerdict.Contradictory, IsRisky: true, expectedActions, StepErrorClassifier.RiskyActionUnverified);
            }
            else
            {
                // Valid "unknown" status; keep checking remaining entries for contradictions before deciding CannotVerify vs Contradictory.
                sawUnknown = true;
                allNotApplied = false;
                allAlreadyAppliedWithProof = false;
            }
        }

        if (seen.Count != expectedActions.Count)
            return new RiskyRetryDecision(RiskyRetryVerdict.Contradictory, IsRisky: true, expectedActions, StepErrorClassifier.RiskyActionUnverified);

        // Mixed already_applied + not_applied across a step's actions is a partial/contradictory state -> straight to a person!
        if (sawNotApplied && sawAlreadyApplied)
            return new RiskyRetryDecision(RiskyRetryVerdict.Contradictory, IsRisky: true, expectedActions, StepErrorClassifier.RiskyActionUnverified);

        if (sawUnknown)
            return new RiskyRetryDecision(RiskyRetryVerdict.CannotVerify, IsRisky: true, expectedActions, StepErrorClassifier.RiskyActionUnverified);

        if (allNotApplied)
            return new RiskyRetryDecision(RiskyRetryVerdict.VerifiedNotApplied, IsRisky: true, expectedActions, null);

        if (allAlreadyAppliedWithProof)
            return new RiskyRetryDecision(RiskyRetryVerdict.AlreadyApplied, IsRisky: true, expectedActions, StepErrorClassifier.ActionAlreadyApplied);

        return new RiskyRetryDecision(RiskyRetryVerdict.Contradictory, IsRisky: true, expectedActions, StepErrorClassifier.RiskyActionUnverified);
    }

    /// <summary>
    /// Validates structured proof fields against <paramref name="expected"/>'s <c>check_kind</c> and pre-step fixed
    /// <c>target</c> (including <c>expected_head_sha</c>). <c>external</c> can NEVER prove success (always <c>false</c>).
    /// </summary>
    public static bool IsValidProof(EffectCheckAction expected, EffectCheckProof? proof)
    {
        if (proof is null) return false;
        var target = expected.Target;
        return expected.CheckKind switch
        {
            CheckCommit => IsFullCommitSha(proof.CommitId)
                && IsFullCommitSha(proof.ParentId)
                && IsFullCommitSha(proof.TreeId)
                && MatchesOptionalHex(target?.ExpectedParentId, proof.ParentId)
                && MatchesOptionalHex(target?.ExpectedTreeId, proof.TreeId)
                && MatchesOptionalHex(target?.ExpectedHeadSha, proof.CommitId),

            CheckPush => IsSafeRepo(proof.Repository)
                && IsSafeRef(proof.RemoteRef)
                && IsFullCommitSha(proof.HeadSha)
                && MatchesOptionalExact(target?.Repository, proof.Repository, ignoreCase: true)
                && MatchesOptionalExact(target?.RemoteRef, proof.RemoteRef, ignoreCase: false)
                && MatchesOptionalHex(target?.ExpectedHeadSha, proof.HeadSha),

            CheckPullRequest => IsSafeRepo(proof.Repository)
                && proof.PrNumber is > 0
                && IsSafeRef(proof.BaseRef)
                && IsSafeRef(proof.HeadRef)
                && IsFullCommitSha(proof.HeadSha)
                && MatchesOptionalExact(target?.Repository, proof.Repository, ignoreCase: true)
                && (target?.PrNumber is null || target.PrNumber == proof.PrNumber)
                && MatchesOptionalExact(target?.BaseRef, proof.BaseRef, ignoreCase: false)
                && MatchesOptionalExact(target?.HeadRef, proof.HeadRef, ignoreCase: false)
                && MatchesOptionalHex(target?.ExpectedHeadSha, proof.HeadSha),

            CheckMerge => IsSafeRepo(proof.Repository)
                && proof.PrNumber is > 0
                && IsFullCommitSha(proof.MergeCommitSha)
                && MatchesOptionalExact(target?.Repository, proof.Repository, ignoreCase: true)
                && (target?.PrNumber is null || target.PrNumber == proof.PrNumber)
                && (target?.ExpectedHeadSha is null || (IsFullCommitSha(proof.HeadSha) && MatchesOptionalHex(target.ExpectedHeadSha, proof.HeadSha))),

            CheckIssue => IsSafeRepo(proof.Repository)
                && IsSafeOpaqueId(proof.IssueId)
                && MatchesOptionalExact(target?.Repository, proof.Repository, ignoreCase: true)
                && MatchesOptionalExact(target?.IssueId, proof.IssueId, ignoreCase: false),

            CheckComment => IsSafeRepo(proof.Repository)
                && IsSafeOpaqueId(proof.IssueId)
                && IsSafeOpaqueId(proof.CommentId)
                && MatchesOptionalExact(target?.Repository, proof.Repository, ignoreCase: true)
                && MatchesOptionalExact(target?.IssueId, proof.IssueId, ignoreCase: false)
                && MatchesOptionalExact(target?.CommentId, proof.CommentId, ignoreCase: false),

            CheckDeploy => IsSafeOpaqueId(proof.Environment)
                && IsSafeOpaqueId(proof.DeploymentId)
                && IsFullCommitSha(proof.HeadSha)
                && MatchesOptionalExact(target?.Environment, proof.Environment, ignoreCase: true)
                && MatchesOptionalHex(target?.ExpectedHeadSha, proof.HeadSha),

            // Contract: `external` can never prove success, so it always counts as contradictory/unprovable.
            CheckExternal => false,
            _ => false,
        };
    }

    public static bool ReceiptReportedActionDone(string? receiptJson, IReadOnlyList<EffectCheckAction>? actions = null)
    {
        if (string.IsNullOrWhiteSpace(receiptJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (string.Equals(ReadString(root, "action_outcome"), "done", StringComparison.OrdinalIgnoreCase))
                return true;
            if (actions is { Count: > 0 } && root.TryGetProperty("calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
            {
                var hasRelative = actions.Any(a => a.ReceiptCallIndex is not null);
                var riskyIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var a in actions)
                {
                    if (a.ReceiptCallIndex is { } relIdx)
                        riskyIds.Add($"call-{relIdx}");
                    else if (!hasRelative && a.CallIndex >= 0)
                        riskyIds.Add($"call-{a.CallIndex}");
                }
                foreach (var c in calls.EnumerateArray())
                {
                    if (c.ValueKind != JsonValueKind.Object) continue;
                    var status = ReadString(c, "status");
                    if (!string.Equals(status, "done", StringComparison.OrdinalIgnoreCase)) continue;
                    var id = ReadString(c, "id");
                    if (id is not null && riskyIds.Contains(id))
                        return true;
                }
            }
        }
        catch (JsonException) { }
        return false;
    }

    private static bool ReceiptReportedCallDone(string? receiptJson, EffectCheckAction action)
    {
        var idx = action.ReceiptCallIndex ?? (action.CallIndex >= 0 ? action.CallIndex : -1);
        if (idx < 0 || string.IsNullOrWhiteSpace(receiptJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("calls", out var calls)
                || calls.ValueKind != JsonValueKind.Array)
                return false;
            var wantedId = $"call-{idx}";
            foreach (var c in calls.EnumerateArray())
            {
                if (c.ValueKind != JsonValueKind.Object) continue;
                if (string.Equals(ReadString(c, "id"), wantedId, StringComparison.Ordinal)
                    && string.Equals(ReadString(c, "status"), "done", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch (JsonException) { }
        return false;
    }

    private static EffectCheckTarget? ExtractTarget(JsonElement call)
    {
        var hasParams = call.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object;
        string? FromParams(params string[] names)
        {
            if (!hasParams) return null;
            foreach (var n in names)
                if (ReadString(p, n) is { } v) return v;
            return null;
        }
        long? LongFromParams(params string[] names)
        {
            if (!hasParams) return null;
            foreach (var n in names)
            {
                if (!p.TryGetProperty(n, out var el)) continue;
                if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var num) && num > 0) return num;
                if (el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), out var parsed) && parsed > 0) return parsed;
            }
            return null;
        }

        var target = new EffectCheckTarget
        {
            Repository = FromParams("repository", "repo"),
            RemoteRef = FromParams("remote_ref", "ref", "branch"),
            BaseRef = ReadString(call, "base_ref") ?? FromParams("base_ref", "base"),
            HeadRef = FromParams("head_ref", "head"),
            ExpectedParentId = FromParams("expected_parent_id", "parent_id"),
            ExpectedTreeId = FromParams("expected_tree_id", "tree_id"),
            ExpectedHeadSha = FromParams("expected_head_sha", "head_sha", "commit", "expected_commit_sha"),
            PrNumber = LongFromParams("pr_number", "number", "pull_request", "pr"),
            IssueId = FromParams("issue_id", "issue"),
            CommentId = FromParams("comment_id", "comment"),
            Environment = FromParams("environment", "env"),
        };
        return target.IsEmpty ? null : target;
    }

    private static bool MatchesOptionalHex(string? expected, string? actual)
        => expected is null || string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);

    private static bool MatchesOptionalExact(string? expected, string? actual, bool ignoreCase)
        => expected is null || string.Equals(expected, actual, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>Full Git object SHA (40 hex chars for SHA-1 or 64 hex chars for SHA-256).</summary>
    private static bool IsFullCommitSha(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length is not (40 or 64)) return false;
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
        if (t is "read" or "grep" or "glob" or "ls" or "find" or "list" or "search" or "view"
            or "git_read" or "forge_read" or "tracker_read")
            return false;
        if (t is "edit" or "write" or "create" or "delete" or "patch" or "multiedit" or "notebookedit")
            return false;
        if (t is "bash" or "shell" or "terminal" or "exec")
            return true;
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
