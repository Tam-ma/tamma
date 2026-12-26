using System.Text.Json;

namespace Tamma.Activities.BrainCell;

/// <summary>
/// Classification of a step receipt for retry-with-backoff and lasting-error routing.
/// Pure and self-contained so it carries directly into the real-activity flow rebuild.
/// </summary>
public enum StepErrorKind
{
    /// <summary>The step succeeded (not an error).</summary>
    None,

    /// <summary>
    /// Transient error (<c>network</c>, <c>timeout</c>, <c>server_error</c>, <c>busy</c>, <c>rate_limit</c>):
    /// retried without asking anyone, following the backoff pause schedule.
    /// </summary>
    Temporary,

    /// <summary>
    /// Used-up account limit (<c>account_limit</c>, <c>quota_exhausted</c>): Desktop's <c>ProviderHub</c>
    /// switches to the next account immediately with no pause; the cell never inserts a backoff wait.
    /// </summary>
    AccountLimit,

    /// <summary>
    /// A required tool is missing (<c>tool_missing</c>): never temporary; routed as a lasting error.
    /// </summary>
    MissingTool,

    /// <summary>
    /// Any non-temporary failure: wrong result, refusal, failed check, blocked, invalid output, or unknown reason.
    /// </summary>
    Lasting,
}

/// <param name="Kind">Error category.</param>
/// <param name="ReasonCode">Closed canonical reason code (never free text).</param>
/// <param name="RetryAfterMs">Optional server-requested wait in milliseconds when reported by a temporary error.</param>
public sealed record StepErrorClassification(StepErrorKind Kind, string? ReasonCode, long? RetryAfterMs = null);

/// <summary>
/// Fail-closed classifier for step receipts. Only explicitly declared transient failure codes on a
/// <c>failed</c> receipt (with no refusal or failed check flags) are classified as <see cref="StepErrorKind.Temporary"/>.
/// A wrong result, a refusal, a failed check, or an account limit is never temporary.
/// </summary>
public static class StepErrorClassifier
{
    // Canonical temporary error families
    public const string Network = "network";
    public const string Timeout = "timeout";
    public const string ServerError = "server_error";
    public const string Busy = "busy";
    public const string RateLimit = "rate_limit";

    // Canonical lasting / special error codes
    public const string TemporaryErrorExhausted = "temporary_error";
    public const string RetryAfterExceedsWindow = "retry_after_exceeds_window";
    public const string AccountLimit = "account_limit";
    public const string ToolMissing = "tool_missing";
    public const string RiskyActionUnverified = "risky_action_unverified";
    public const string ActionAlreadyApplied = "action_already_applied";
    public const string ActionDenied = "action_denied";
    public const string ApprovalMissing = "approval_missing";
    public const string CheckFailed = "check_failed";
    public const string WrongResult = "wrong_result";
    public const string StepFailed = "step_failed";

    private static readonly IReadOnlyDictionary<string, string> s_temporaryMap =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Network] = Network,
            ["network_error"] = Network,
            ["unreachable"] = Network,
            ["provider_turn.network"] = Network,
            ["git_action.network"] = Network,
            ["tracker_action.network"] = Network,
            ["forge_action.network"] = Network,

            [Timeout] = Timeout,
            ["timed_out"] = Timeout,
            ["provider_turn.timeout"] = Timeout,
            ["git_action.timeout"] = Timeout,
            ["tracker_action.timeout"] = Timeout,
            ["forge_action.timeout"] = Timeout,

            [ServerError] = ServerError,
            ["service_unavailable"] = ServerError,
            ["unavailable"] = ServerError,
            ["provider_turn.server_error"] = ServerError,
            ["provider_turn.unavailable"] = ServerError,
            ["tracker_action.server_error"] = ServerError,
            ["forge_action.server_error"] = ServerError,

            [Busy] = Busy,
            ["overloaded"] = Busy,
            ["provider_turn.busy"] = Busy,
            ["provider_turn.overloaded"] = Busy,

            [RateLimit] = RateLimit,
            ["rate_limited"] = RateLimit,
            ["provider_turn.rate_limit"] = RateLimit,
            ["provider_turn.rate_limited"] = RateLimit,
            ["tracker_action.rate_limit"] = RateLimit,
            ["forge_action.rate_limit"] = RateLimit,
        };

    private static readonly HashSet<string> s_accountLimitCodes = new(StringComparer.Ordinal)
    {
        AccountLimit,
        "quota_exhausted",
        "provider_turn.quota_exhausted",
        "provider_turn.account_limit",
    };

    private static readonly HashSet<string> s_missingToolCodes = new(StringComparer.Ordinal)
    {
        ToolMissing,
        "missing_tool",
        "provider_turn.tool_unavailable",
    };

    private static readonly HashSet<string> s_otherKnownCodes = new(StringComparer.Ordinal)
    {
        TemporaryErrorExhausted,
        RetryAfterExceedsWindow,
        RiskyActionUnverified,
        ActionAlreadyApplied,
        ActionDenied,
        CheckFailed,
        WrongResult,
        StepFailed,
    };

    /// <summary>
    /// True when <paramref name="code"/> is a closed error reason code accepted on <c>StepReceipt.reason_code</c>
    /// for clients declaring <c>temporary_error_retry</c>.
    /// </summary>
    public static bool IsKnownReasonCode(string? code)
        => !string.IsNullOrEmpty(code)
           && (s_temporaryMap.ContainsKey(code)
               || s_accountLimitCodes.Contains(code)
               || s_missingToolCodes.Contains(code)
               || s_otherKnownCodes.Contains(code));

    /// <summary>Classifies a wire <c>StepReceipt</c> JSON string (fail-closed).</summary>
    public static StepErrorClassification Classify(string? receiptJson)
    {
        if (string.IsNullOrWhiteSpace(receiptJson))
            return new StepErrorClassification(StepErrorKind.Lasting, "invalid_receipt");

        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new StepErrorClassification(StepErrorKind.Lasting, "invalid_receipt");

            // Refusals and unapproved actions are NEVER temporary.
            if (TryString(root, "action_outcome", out var actionOutcome))
            {
                switch (actionOutcome)
                {
                    case "denied":
                        return new StepErrorClassification(StepErrorKind.Lasting, ActionDenied);
                    case "needs_approval":
                        return new StepErrorClassification(StepErrorKind.Lasting, ApprovalMissing);
                    case DesktopActionOutcomes.NothingToDo:
                        return new StepErrorClassification(StepErrorKind.Lasting, DesktopActionOutcomes.ReasonNothingToCommit);
                }
            }

            // Failed checks are NEVER temporary.
            if (IsFalse(root, WaitForDesktopStepActivity.FlagTestsPassed)
                || IsFalse(root, WaitForDesktopStepActivity.FlagLintPassed)
                || IsFalse(root, WaitForDesktopStepActivity.FlagReviewApproved))
            {
                return new StepErrorClassification(StepErrorKind.Lasting, CheckFailed);
            }

            if (!TryString(root, "status", out var status))
                return new StepErrorClassification(StepErrorKind.Lasting, "invalid_receipt");

            var reasonCode = TryString(root, "reason_code", out var rc) ? rc : null;
            var noteTokens = ExtractExactNoteTokens(root);

            switch (status)
            {
                case "succeeded":
                    return new StepErrorClassification(StepErrorKind.None, null);

                // A wrong result or revision request is NEVER temporary.
                case "needs_revision":
                    return new StepErrorClassification(StepErrorKind.Lasting, WrongResult);

                // Blocked steps are never temporary; check for missing tool or account limit so the reason carries.
                case "blocked":
                    if (MatchesSet(reasonCode, noteTokens, s_missingToolCodes))
                        return new StepErrorClassification(StepErrorKind.MissingTool, ToolMissing);
                    if (MatchesSet(reasonCode, noteTokens, s_accountLimitCodes))
                        return new StepErrorClassification(StepErrorKind.AccountLimit, AccountLimit);
                    return new StepErrorClassification(StepErrorKind.Lasting, "blocked");

                case "failed":
                    // Account limit is never temporary (Desktop rotates to the next account immediately).
                    if (MatchesSet(reasonCode, noteTokens, s_accountLimitCodes))
                        return new StepErrorClassification(StepErrorKind.AccountLimit, AccountLimit);

                    // Missing tool is never temporary.
                    if (MatchesSet(reasonCode, noteTokens, s_missingToolCodes))
                        return new StepErrorClassification(StepErrorKind.MissingTool, ToolMissing);

                    // Temporary errors: only closed allowlist codes.
                    if (TryTemporaryCanonical(reasonCode, noteTokens, out var canonical))
                    {
                        var retryAfterMs = ExtractRetryAfterMs(root);
                        return new StepErrorClassification(StepErrorKind.Temporary, canonical, retryAfterMs);
                    }

                    return new StepErrorClassification(StepErrorKind.Lasting, reasonCode ?? StepFailed);

                default:
                    return new StepErrorClassification(StepErrorKind.Lasting, StepFailed);
            }
        }
        catch (JsonException)
        {
            return new StepErrorClassification(StepErrorKind.Lasting, "invalid_receipt");
        }
    }

    private static bool TryTemporaryCanonical(string? reasonCode, IReadOnlyList<string> noteTokens, out string canonical)
    {
        if (reasonCode is not null)
            return s_temporaryMap.TryGetValue(reasonCode, out canonical!);

        foreach (var token in noteTokens)
        {
            if (s_temporaryMap.TryGetValue(token, out canonical!))
                return true;
        }

        canonical = string.Empty;
        return false;
    }

    private static bool MatchesSet(string? reasonCode, IReadOnlyList<string> noteTokens, HashSet<string> codes)
    {
        if (reasonCode is not null)
            return codes.Contains(reasonCode);

        foreach (var token in noteTokens)
        {
            if (codes.Contains(token))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Splits semicolon-separated closed reason tokens from <c>notes</c>. Only exact token matches against
    /// closed sets are ever inspected (free text never matches).
    /// </summary>
    private static IReadOnlyList<string> ExtractExactNoteTokens(JsonElement root)
    {
        if (!TryString(root, "notes", out var notes) || string.IsNullOrWhiteSpace(notes))
            return Array.Empty<string>();
        return notes.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static long? ExtractRetryAfterMs(JsonElement root)
    {
        if (root.TryGetProperty("retry_after_ms", out var ms) && ms.ValueKind == JsonValueKind.Number
            && ms.TryGetInt64(out var msVal) && msVal > 0)
            return msVal;

        if (root.TryGetProperty("retry_after_seconds", out var sec) && sec.ValueKind == JsonValueKind.Number
            && sec.TryGetInt64(out var secVal) && secVal > 0)
        {
            return secVal > long.MaxValue / 1000 ? long.MaxValue : secVal * 1000L;
        }

        return null;
    }

    private static bool TryString(JsonElement root, string name, out string value)
    {
        if (root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            && prop.GetString() is { Length: > 0 } s)
        {
            value = s;
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static bool IsFalse(JsonElement root, string name)
        => root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.False;
}
