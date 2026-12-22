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
///   <item><description>Otherwise a short retry time (an hour or less), a per-minute or
///   per-second window, a concurrency cap, an exhausted resource or an overload mean rate
///   limited. A wait of days is not short.</description></item>
///   <item><description>Otherwise "quota", "billing", "credit" or "monthly" as words mean used up.</description></item>
///   <item><description>Otherwise a rate limit or "too many requests" means rate limited.</description></item>
///   <item><description>Otherwise any other "limit reached" means used up.</description></item>
/// </list>
/// A word inside a path, file name or identifier (<c>/srv/billing</c>, <c>monthly_summary.csv</c>,
/// <c>credit_card</c>, <c>accredited</c>) does not count. For a 400 or 403 only rule 1 applies
/// (<see cref="Classify"/> with <c>strongOnly</c>).
/// </summary>
public static class ProviderLimit
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);

    // A word not glued to a path, file name or identifier. A sentence-final period is fine
    // ("…your quota."); a period followed by a word character is a file name ("billing.rs").
    private static string Word(string w) => $@"(?<![\w/.]){w}(?!\.\w|[\w/])";

    private static readonly Regex UsedUpPlan = new(string.Join("|",
        @"\b(?:usage|daily|weekly|monthly|session|hourly|hour|spend|plan)\s+limit",
        @"\bper[- ]day\b", @"(?-i:PerDay)(?=Per|-|\b)", @"\(?\b(?:RPD|TPD)\b\)?", @"\b(?:requests|tokens)\s+per\s+day\b",
        @"\bout\s+of\s+(?:usage|credits?)\b",
        @"\binsufficient\s+(?:credits?|balance|funds)\b",
        @"\bcredit\s+(?:balance|limit)\b",
        @"\badd\s+\d+\s+credits?\b",
        @"insufficient_quota"), Options, Timeout);

    // A retry time; ShortWindow below decides whether it is short (an hour or less).
    private static readonly Regex RetryIn = new(
        @"\b(?:try\s+again|retry)\s+(?:in|after)\s+(?:(?<m>\d+)m(?<s>\d+(?:\.\d+)?)s|(?<n>\d+(?:\.\d+)?)\s*(?<u>ms|s|secs?|seconds?|m|mins?|minutes?|h|hours?)\b)",
        Options, Timeout);

    private const double ShortWindowSeconds = 3600;

    private static readonly Regex ShortRetry = new(string.Join("|",
        @"\bper[- ](?:minute|second|min|sec)\b", @"(?-i:Per(?:Minute|Second))(?=Per|-|\b)", @"\b(?:RPM|TPM|RPS)\b",
        @"\b(?:requests|tokens)\s+per\s+min\b",
        @"""retryDelay""\s*:\s*""\d{1,3}(?:\.\d+)?s""",
        @"\bconcurrency\b", @"resource[_ ]exhausted", @"\boverloaded\b"), Options, Timeout);

    private static readonly Regex UsedUpWord = new(
        string.Join("|", Word("quota"), Word("billing"), Word("credits?"), Word("monthly")), Options, Timeout);

    private static readonly Regex RateLimit = new(
        @"rate[_ ]limit|too\s+many\s+requests", Options, Timeout);

    private static readonly Regex LimitReached = new(@"\blimit\s+reached\b", Options, Timeout);

    /// <summary>The limit kind of an error text. <paramref name="strongOnly"/> applies only the
    /// first rule (a plan window or credits): use it for a 400 or 403, where words such as
    /// "quota" or "limit reached" may name something else (a schema field, a context limit).</summary>
    public static ProviderLimitKind Classify(string? text, bool strongOnly = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return ProviderLimitKind.None;
        try
        {
            if (UsedUpPlan.IsMatch(text)) return ProviderLimitKind.UsedUp;
            if (strongOnly) return ProviderLimitKind.None;
            if (HasShortRetry(text) || ShortRetry.IsMatch(text)) return ProviderLimitKind.RateLimited;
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

    /// <summary>A retry time of an hour or less ("retry in 36.5s", "7m12s"). A wait of
    /// days, or "retry after 86400 seconds", is not short.</summary>
    private static bool HasShortRetry(string text) => RetrySeconds(text).Any(s => s <= ShortWindowSeconds);

    /// <summary>The first retry time an error text gives ("try again in 1.5s"), or null.</summary>
    public static TimeSpan? RetryWait(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            foreach (var seconds in RetrySeconds(text))
                return seconds <= TimeSpan.FromDays(366).TotalSeconds ? TimeSpan.FromSeconds(seconds) : null;
        }
        catch (RegexMatchTimeoutException)
        {
            // Too odd to read quickly: no time.
        }
        return null;
    }

    private static IEnumerable<double> RetrySeconds(string text)
    {
        foreach (Match m in RetryIn.Matches(text))
        {
            if (m.Groups["m"].Success)
            {
                yield return double.Parse(m.Groups["m"].Value, System.Globalization.CultureInfo.InvariantCulture) * 60
                    + double.Parse(m.Groups["s"].Value, System.Globalization.CultureInfo.InvariantCulture);
                continue;
            }
            var n = double.Parse(m.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture);
            var unit = m.Groups["u"].Value.ToLowerInvariant();
            yield return unit switch
            {
                "ms" => n / 1000,
                "h" or "hour" or "hours" => n * 3600,
                _ when unit.StartsWith('m') => n * 60,
                _ => n,
            };
        }
    }
}
