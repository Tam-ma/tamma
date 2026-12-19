using System.Text.RegularExpressions;

namespace Tamma.Core.Text;

/// <summary>Why a provider refused a call for the account's own billing or sign-in.</summary>
public enum AccountRefusalKind
{
    /// <summary>Not a billing or sign-in refusal.</summary>
    None,

    /// <summary>A payment is past due or was declined.</summary>
    BillingPastDue,

    /// <summary>The subscription or plan can't be used: expired, cancelled, inactive, or the
    /// workspace or organization is disabled.</summary>
    SubscriptionUnusable,

    /// <summary>The sign-in or token expired or was revoked.</summary>
    SignInExpired,

    /// <summary>No sign-in or key at all.</summary>
    NotSignedIn,
}

/// <summary>
/// Reads a provider's error text as a billing or sign-in refusal (port of tamma-desktop
/// <c>harness::account_refusal</c>). Asking the same account again only fails again, so the
/// account counts as unavailable and the work moves on at once. A billing refusal wins over
/// sign-in words (Claude Code's past-due text says to "renew"). Running out of usage is not a
/// refusal: "upgrade your subscription to increase your limits" stays a used-up plan
/// (<see cref="ProviderLimit"/>).
/// </summary>
public static class AccountRefusal
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex PastDue = new(string.Join("|",
        @"\bpayment (?:is |was )?(?:past[ -]due|overdue)\b",
        @"\bpast[ -]due (?:payment|balance|invoice|account)\b",
        @"\b(?:payment|card|payment method) (?:was |has been )?declined\b",
        @"\bunpaid invoice\b"), Options, Timeout);

    private static readonly Regex Unusable = new(string.Join("|",
        @"\b(?:can't|can’t|cannot|can not|unable to) use your [\w .()-]{0,40}\b(?:subscription|plan)\b",
        // "ended" only when the sentence ends there: "your plan has ended its monthly allotment"
        // is a used-up limit, not a refusal.
        @"\b(?:subscription|membership|plan) (?:has been |has |is |was )?(?:expired|cancell?ed|inactive|not active|suspended|paused)\b",
        @"\b(?:subscription|membership|plan) (?:has |is |was )?ended(?=\s*(?:[.!;,]|$))",
        @"\bno active (?:subscription|plan|membership)\b",
        @"\b(?:does not|doesn't|doesn’t) have an active (?:subscription|plan|membership)\b",
        @"\b(?:account|workspace|organization|organisation) (?:has been |is |was )?(?:suspended|disabled|deactivated|banned)\b",
        @"\bdeactivated_workspace\b|\boauth_not_allowed_for_organization\b",
        @"\baccount is not eligible\b|\bnot eligible for (?:gemini|code assist|this (?:plan|service))\b",
        @"\bto use codex with your chatgpt plan\b"), Options, Timeout);

    private static readonly Regex Expired = new(string.Join("|",
        // A sign-in token said to be expired, revoked or invalid: a qualified token ("access
        // token expired"), or one with a verb ("token has expired", "token is invalid"). A
        // bare "token invalid" is too loose (a JSON parser's "Unexpected token invalid").
        @"\b(?:oauth|access|auth|authentication|refresh|id|bearer) token (?:has |is |was )?(?:expired|revoked|invalid)\b",
        @"\btoken (?:has |is |was )(?:been )?(?:expired|revoked|invalid)\b",
        @"\bexpired (?:oauth |access |auth )?token\b",
        @"\b(?:sign-in|login|credentials?) (?:has |have )?expired\b",
        @"\bcould not be refreshed\b|\brefresh_token_reused\b|\binvalid_grant\b",
        @"\b(?:sign|log) (?:out and (?:sign|log) )?in again\b|\bre-?authenticate\b",
        // Codex: "Your authentication token has been invalidated. Please try signing in again."
        @"\btoken (?:has been |was )?invalidated\b|\b(?:signing|logging) in again\b",
        // Gemini, with HTTP 400: "API key expired. Please renew the API key." (these exact words).
        @"\bapi key expired\b"), Options, Timeout);

    private static readonly Regex SignedOut = new(string.Join("|",
        @"\bnot (?:logged|signed) in\b",
        @"\b(?:login|sign-in|sign in|authentication) (?:is )?required\b",
        @"\bplease (?:run /login|log ?in|sign ?in)\b|\brun /login\b",
        @"\bno (?:auth(?:entication)? )?credentials (?:found|configured)\b",
        @"\binvalid api key\b|\bproviderautherror\b",
        // A bare 401: "Missing bearer or basic authentication in header".
        @"\bmissing bearer (?:or basic )?authentication\b",
        // Gemini, with HTTP 400 INVALID_ARGUMENT: "API key not valid. Please pass a valid API
        // key." (reason API_KEY_INVALID). Only these exact words: a 400 is otherwise a bad request.
        @"\bapi key not valid\b|\bapi_key_invalid\b"), Options, Timeout);

    /// <summary>The refusal an error text shows, or <see cref="AccountRefusalKind.None"/>.</summary>
    public static AccountRefusalKind Classify(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return AccountRefusalKind.None;
        try
        {
            if (PastDue.IsMatch(text)) return AccountRefusalKind.BillingPastDue;
            if (Unusable.IsMatch(text)) return AccountRefusalKind.SubscriptionUnusable;
            if (Expired.IsMatch(text)) return AccountRefusalKind.SignInExpired;
            if (SignedOut.IsMatch(text)) return AccountRefusalKind.NotSignedIn;
        }
        catch (RegexMatchTimeoutException)
        {
            // Too odd to read quickly: not a refusal.
        }
        return AccountRefusalKind.None;
    }

    /// <summary>
    /// How long a refused account is out of rotation before it is tried again, in case the bill
    /// was paid or the sign-in renewed meanwhile (tamma-desktop #897: refused accounts expire
    /// after a bounded time). The provider's breaker then goes half-open: the calls in flight at
    /// that moment reach it (the SaaS does not limit them to one), and the next refusal holds it
    /// again at once.
    /// </summary>
    public static readonly TimeSpan Hold = TimeSpan.FromMinutes(30);

    /// <summary>True for a payment or subscription refusal (not a sign-in one).</summary>
    public static bool IsBilling(AccountRefusalKind kind) =>
        kind is AccountRefusalKind.BillingPastDue or AccountRefusalKind.SubscriptionUnusable;
}
