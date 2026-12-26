using System.Text.Json;

namespace Tamma.Activities.BrainCell;

/// <summary>Classification of a non-succeeded desktop step receipt.</summary>
public enum StepErrorKind
{
    /// <summary>Not an error (step succeeded).</summary>
    None,

    /// <summary>Transient external failure eligible for automatic retry with backoff.</summary>
    Temporary,

    /// <summary>Account usage/quota limit: Desktop switches accounts with no check, pause, or question.</summary>
    AccountLimit,

    /// <summary>Required local tool is missing: lasting error routed via tool-availability.</summary>
    MissingTool,

    /// <summary>Lasting error (wrong result, refusal, failed check, unknown failure): never retried automatically.</summary>
    Lasting,
}

/// <param name="Kind">Error category.</param>
/// <param name="ReasonCode">Closed canonical reason code (or null when <see cref="StepErrorKind.None"/>).</param>
/// <param name="RetryAfterMs">Optional server-requested wait in milliseconds when reported by a temporary error.</param>
/// <param name="HasDoneCalls">True when the full receipt reported <c>action_outcome: "done"</c> or any entry in <c>calls[]</c> with <c>status: "done"</c>.</param>
public sealed record StepErrorClassification(StepErrorKind Kind, string? ReasonCode, long? RetryAfterMs = null, bool HasDoneCalls = false);

/// <summary>
/// Fail-closed classifier for step receipts (Round-3 closed contract).
/// Only the 5 canonical temporary codes (<c>network</c>, <c>timeout</c>, <c>server_error</c>, <c>busy</c>, <c>rate_limit</c>)
/// on a <c>failed</c> receipt — with NO refused single calls, NO nested refusals, and NO failed check/proof flags — are
/// classified as <see cref="StepErrorKind.Temporary"/>. No synonyms (Desktop translates); free-text <c>notes</c> are never parsed.
/// </summary>
public static class StepErrorClassifier
{
    // Closed temporary reason codes (ONLY these 5, ONLY on status == "failed").
    public const string Network = "network";
    public const string Timeout = "timeout";
    public const string ServerError = "server_error";
    public const string Busy = "busy";
    public const string RateLimit = "rate_limit";

    // Closed lasting reason codes accepted on StepReceipt.reason_code.
    public const string AccountLimit = "account_limit";
    public const string ToolMissing = "tool_missing";
    public const string StepFailed = "step_failed";
    public const string ActionDenied = "action_denied";
    public const string ApprovalMissing = "approval_missing";
    public const string CheckFailed = "check_failed";
    public const string WrongResult = "wrong_result";

    // Cell-only wait reasons (emitted by the cell, NOT accepted as StepReceipt.reason_code).
    public const string TemporaryErrorExhausted = "temporary_error";
    public const string RetryAfterExceedsWindow = "retry_after_exceeds_window";
    public const string RiskyActionUnverified = "risky_action_unverified";
    public const string ActionAlreadyApplied = "action_already_applied";

    private static readonly HashSet<string> s_temporaryCodes = new(StringComparer.Ordinal)
    {
        Network,
        Timeout,
        ServerError,
        Busy,
        RateLimit,
    };

    private static readonly HashSet<string> s_lastingReceiptCodes = new(StringComparer.Ordinal)
    {
        AccountLimit,
        ToolMissing,
        StepFailed,
        ActionDenied,
        ApprovalMissing,
        CheckFailed,
        WrongResult,
    };

    /// <summary>
    /// True when <paramref name="code"/> is one of the 12 closed receipt error codes accepted on
    /// <c>StepReceipt.reason_code</c> for clients declaring <c>temporary_error_retry</c>.
    /// No synonyms; Desktop translates provider/local errors to this closed set.
    /// </summary>
    public static bool IsKnownReasonCode(string? code)
        => !string.IsNullOrEmpty(code)
           && (s_temporaryCodes.Contains(code) || s_lastingReceiptCodes.Contains(code));

    /// <summary>True when <paramref name="code"/> is one of the 5 closed temporary error codes.</summary>
    public static bool IsTemporaryCode(string? code)
        => !string.IsNullOrEmpty(code) && s_temporaryCodes.Contains(code);

    /// <summary>True when <paramref name="code"/> is one of the cell-only wait reason codes.</summary>
    public static bool IsCellOnlyWaitReason(string? code)
        => code is TemporaryErrorExhausted or RetryAfterExceedsWindow;

    /// <summary>
    /// Classifies a step receipt JSON string using strictly structured fields.
    /// Fail-closed: unreadable, missing, refused calls, failed proof/checks, or non-<c>failed</c> receipts are NEVER temporary.
    /// </summary>
    public static StepErrorClassification Classify(string? receiptJson)
    {
        if (string.IsNullOrWhiteSpace(receiptJson))
            return new StepErrorClassification(StepErrorKind.Lasting, StepFailed);

        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new StepErrorClassification(StepErrorKind.Lasting, StepFailed);

            var status = ReadString(root, "status");
            if (status == "succeeded")
                return new StepErrorClassification(StepErrorKind.None, null);

            var actionOutcome = ReadString(root, "action_outcome");
            if (actionOutcome == "denied")
                return new StepErrorClassification(StepErrorKind.Lasting, ActionDenied);
            if (actionOutcome == "needs_approval")
                return new StepErrorClassification(StepErrorKind.Lasting, ApprovalMissing);

            if (HasCallWithStatus(root, "denied"))
                return new StepErrorClassification(StepErrorKind.Lasting, ActionDenied);
            if (HasCallWithStatus(root, "needs_approval"))
                return new StepErrorClassification(StepErrorKind.Lasting, ApprovalMissing);

            var hasDoneCalls = actionOutcome == "done" || HasCallWithStatus(root, "done");
            var reasonCode = ReadString(root, "reason_code");

            // Refusals or failed checks/proofs (including failed calls in calls[]) take precedence over
            // account_limit and temporary errors so failed checks never trigger an automatic retry.
            if (HasFailedCheckOrRefusal(root))
                return new StepErrorClassification(StepErrorKind.Lasting, CheckFailed, HasDoneCalls: hasDoneCalls);

            // account_limit on a failed receipt (with no failed check or refusal) is classified as AccountLimit
            // even if earlier calls in the step reported done; WaitForDesktopStepActivity uses HasDoneCalls to
            // warn the person and forbid automatic retry.
            if (status == "failed" && reasonCode == AccountLimit)
                return new StepErrorClassification(StepErrorKind.AccountLimit, AccountLimit, HasDoneCalls: hasDoneCalls);

            // Once an action has reported done, it must never be treated as a retryable error.
            if (actionOutcome == "done")
                return new StepErrorClassification(StepErrorKind.None, null, HasDoneCalls: true);

            // Only a "failed" receipt can ever be a temporary error or missing tool.
            // "needs_revision" and "blocked" are never retried by backoff.
            if (status == "needs_revision")
                return new StepErrorClassification(StepErrorKind.Lasting, WrongResult);
            if (status == "blocked")
                return new StepErrorClassification(StepErrorKind.Lasting, StepFailed);
            if (status != "failed")
                return new StepErrorClassification(StepErrorKind.Lasting, StepFailed);

            if (reasonCode is not null)
            {
                if (reasonCode == ToolMissing)
                    return new StepErrorClassification(StepErrorKind.MissingTool, ToolMissing);

                if (s_temporaryCodes.Contains(reasonCode))
                {
                    var retryAfterMs = ExtractRetryAfterMs(root);
                    return new StepErrorClassification(StepErrorKind.Temporary, reasonCode, retryAfterMs);
                }

                if (s_lastingReceiptCodes.Contains(reasonCode))
                    return new StepErrorClassification(StepErrorKind.Lasting, reasonCode);
            }

            // Fail closed: unknown or absent structured reason_code is lasting. Free-text notes are NEVER parsed.
            return new StepErrorClassification(StepErrorKind.Lasting, StepFailed);
        }
        catch (JsonException)
        {
            return new StepErrorClassification(StepErrorKind.Lasting, StepFailed);
        }
    }

    private static bool HasCallWithStatus(JsonElement root, string targetStatus)
    {
        if (!root.TryGetProperty("calls", out var calls) || calls.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var call in calls.EnumerateArray())
        {
            if (call.ValueKind == JsonValueKind.Object
                && string.Equals(ReadString(call, "status"), targetStatus, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// True when the receipt reports any failed check, failed verify_gate/call, failed proof flag,
    /// unmet/untested acceptance criteria, open review issues, or nested refusal.
    /// Aligns with <c>CatalogFlowPolicy.Calls.cs:129</c> and <c>:160</c>.
    /// </summary>
    private static bool HasFailedCheckOrRefusal(JsonElement root)
    {
        if (IsFalse(root, "tests_passed") || IsFalse(root, "lint_passed")
            || IsFalse(root, "review_approved") || IsFalse(root, "build_passed"))
            return true;

        // Nested refusal object.
        if (root.TryGetProperty("refusal", out var refusal) && refusal.ValueKind == JsonValueKind.Object)
            return true;

        // Per-call outcomes in calls[] (e.g. failed verify_gate or refused/failed single call).
        if (root.TryGetProperty("calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
        {
            foreach (var call in calls.EnumerateArray())
            {
                if (call.ValueKind != JsonValueKind.Object) continue;
                var st = ReadString(call, "status");
                if (st is "failed" or "denied" or "needs_approval" or "refused")
                    return true;
            }
        }

        // Open review issues.
        if (root.TryGetProperty("review_issues", out var reviewIssues)
            && reviewIssues.ValueKind == JsonValueKind.Array && reviewIssues.GetArrayLength() > 0)
            return true;

        // Acceptance gaps.
        if (root.TryGetProperty("acceptance", out var acceptance) && acceptance.ValueKind == JsonValueKind.Object)
        {
            if ((acceptance.TryGetProperty("unmet", out var unmet) && unmet.ValueKind == JsonValueKind.Number && unmet.TryGetInt64(out var u) && u > 0)
                || (acceptance.TryGetProperty("untested", out var untested) && untested.ValueKind == JsonValueKind.Number && untested.TryGetInt64(out var t) && t > 0))
                return true;
        }

        // Coding checks / failed tests.
        if (root.TryGetProperty("coding", out var coding) && coding.ValueKind == JsonValueKind.Object)
        {
            if (coding.TryGetProperty("tests_failed", out var tf) && tf.ValueKind == JsonValueKind.Number && tf.TryGetInt64(out var failedCount) && failedCount > 0)
                return true;
            if (HasNonPassingChecks(coding))
                return true;
        }

        // Debug checks / failed repro / root-cause mismatch / masking.
        if (root.TryGetProperty("debug", out var debug) && debug.ValueKind == JsonValueKind.Object)
        {
            if (IsFalse(debug, "repro_passed") || IsFalse(debug, "matches_root_cause"))
                return true;
            if (debug.TryGetProperty("masking", out var masking) && masking.ValueKind == JsonValueKind.Array && masking.GetArrayLength() > 0)
                return true;
            if (HasNonPassingChecks(debug))
                return true;
        }

        return false;
    }

    private static bool HasNonPassingChecks(JsonElement obj)
    {
        if (!obj.TryGetProperty("checks", out var checks) || checks.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var item in checks.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var st = ReadString(item, "status");
            if (st is "failed" or "unavailable" or "refused" or "error")
                return true;
        }
        return false;
    }

    private static long? ExtractRetryAfterMs(JsonElement root)
    {
        if (root.TryGetProperty("retry_after_ms", out var ms) && ms.ValueKind == JsonValueKind.Number && ms.TryGetInt64(out var msVal) && msVal > 0)
            return msVal;
        if (root.TryGetProperty("retry_after_seconds", out var sec) && sec.ValueKind == JsonValueKind.Number && sec.TryGetInt64(out var secVal) && secVal > 0)
            return secVal * 1000L;
        return null;
    }

    private static string? ReadString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()?.Trim() is { Length: > 0 } s ? s : null
            : null;

    private static bool IsFalse(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.False;
}
