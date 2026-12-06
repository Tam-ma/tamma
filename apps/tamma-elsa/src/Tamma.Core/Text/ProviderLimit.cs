using System.Text.RegularExpressions;

namespace Tamma.Core.Text;

/// <summary>What a provider's limit error means.</summary>
public enum ProviderLimitKind
{
    /// <summary>Not a limit error.</summary>
    None,

    /// <summary>A short rate limit: asking the same provider again soon is fine.</summary>
    RateLimited,

    /// <summary>Credits, a plan or a daily-or-longer window is used up: asking the same
    /// provider again now only fails again.</summary>
    UsedUp,
}

/// <summary>
/// Reads a provider's error text (a 429 or 400 body) as a limit kind (port of
/// tamma-desktop #540, round 3: <c>harness::limit_kind</c>). Rules, in order:
/// <list type="number">
///   <item><description>A plan window or credits mean used up: a usage, daily, weekly,
///   monthly, session or hour limit, a per-day window (RPD, TPD), out of usage or credits,
///   insufficient credits, a credit balance or limit, "add N credits",
///   <c>insufficient_quota</c>.</description></item>
///   <item><description>Otherwise a short retry time (seconds or minutes), a per-minute or
///   per-second window, a concurrency cap, an exhausted resource or an overload mean rate
///   limited. A wait of days is not short.</description></item>
///   <item><description>Otherwise "quota", "billing" or "credit" as words mean used up.</description></item>
///   <item><description>Otherwise a rate limit or "too many requests" means rate limited.</description></item>
///   <item><description>Otherwise any other "limit reached" means used up.</description></item>
/// </list>
/// A word inside a path, file name or identifier (<c>/srv/billing</c>, <c>monthly_summary.csv</c>,
/// <c>credit_card</c>, <c>accredited</c>) does not count.
/// </summary>
public static class ProviderLimit
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);

    // A word not glued to a path, file name or identifier.
    private static string Word(string w) => $@"(?<![\w/.]){w}(?![\w/.])";

    private static readonly Regex UsedUpPlan = new(string.Join("|",
        @"\b(?:usage|daily|weekly|monthly|session|hourly|hour|spend|plan)\s+limit",
        Word("monthly"),
        @"\bper[- ]day\b", @"\(?\b(?:RPD|TPD)\b\)?", @"\b(?:requests|tokens)\s+per\s+day\b",
        @"\bout\s+of\s+(?:usage|credits?)\b",
        @"\binsufficient\s+(?:credits?|balance|funds)\b",
        @"\bcredit\s+(?:balance|limit)\b",
        @"\badd\s+\d+\s+credits?\b",
        @"insufficient_quota"), Options, Timeout);

    private static readonly Regex ShortRetry = new(string.Join("|",
        @"\b(?:try\s+again|retry)\s+(?:in|after)\s+\d+(?:\.\d+)?\s*(?:ms|s|sec|secs|seconds?|m|min|mins|minutes?)\b",
        @"\b(?:try\s+again|retry)\s+(?:in|after)\s+\d+m\d+(?:\.\d+)?s\b",
        @"\bper[- ](?:minute|second|min|sec)\b", @"\b(?:RPM|TPM|RPS)\b",
        @"\b(?:requests|tokens)\s+per\s+min\b",
        @"\bconcurrency\b", @"resource[_ ]exhausted", @"\boverloaded\b"), Options, Timeout);

    private static readonly Regex UsedUpWord = new(
        string.Join("|", Word("quota"), Word("billing"), Word("credits?")), Options, Timeout);

    private static readonly Regex RateLimit = new(
        @"rate[_ ]limit|too\s+many\s+requests", Options, Timeout);

    private static readonly Regex LimitReached = new(@"\blimit\s+reached\b", Options, Timeout);

    /// <summary>The limit kind of an error text.</summary>
    public static ProviderLimitKind Classify(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return ProviderLimitKind.None;
        try
        {
            if (UsedUpPlan.IsMatch(text)) return ProviderLimitKind.UsedUp;
            if (ShortRetry.IsMatch(text)) return ProviderLimitKind.RateLimited;
            if (UsedUpWord.IsMatch(text)) return ProviderLimitKind.UsedUp;
            if (RateLimit.IsMatch(text)) return ProviderLimitKind.RateLimited;
            if (LimitReached.IsMatch(text)) return ProviderLimitKind.UsedUp;
        }
        catch (RegexMatchTimeoutException)
        {
            // Too odd to read quickly: keep the provider's own status.
        }
        return ProviderLimitKind.None;
    }
}
