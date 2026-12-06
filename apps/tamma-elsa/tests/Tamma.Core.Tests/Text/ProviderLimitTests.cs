using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Text;

namespace Tamma.Core.Tests.Text;

/// <summary>
/// Port of tamma-desktop #540 (round 3, classifier): a provider's limit error is either used up
/// (no point asking that provider again soon) or a short rate limit (asking again is fine).
/// </summary>
[TestFixture]
public class ProviderLimitTests
{
    [TestCase("{\"error\":{\"type\":\"insufficient_quota\",\"message\":\"You exceeded your current quota, please check your plan and billing details.\"}}")]
    [TestCase("Your credit balance is too low to access the Anthropic API. Please go to Plans & Billing to upgrade or purchase credits.")]
    [TestCase("You've hit your usage limit. Upgrade to Pro or try again in 2 days.")]
    [TestCase("Rate limit reached for gpt-4o on requests per day (RPD): Limit 10000, Used 10000. Please try again in 7m12s.")]
    [TestCase("Rate limit reached for model on tokens per day (TPD): Limit 500000. Please try again in 12m52.8s.")]
    [TestCase("Weekly limit reached")]
    [TestCase("You are out of credits. Add 10 credits to continue.")]
    [TestCase("monthly spend limit exceeded")]
    [TestCase("Quota exceeded for this project")]
    [TestCase("session limit reached")]
    // Gemini's per-day limit also says "retry in 21s"; the day window wins.
    [TestCase("Quota exceeded, quotaId: GenerateRequestsPerDayPerProjectPerModel-FreeTier. Please retry in 21s.")]
    [TestCase("You have no credits.")]
    [TestCase("Quota exceeded. Please retry after 86400 seconds.")]
    public void A_used_up_limit_is_used_up(string text)
        => ProviderLimit.Classify(text).Should().Be(ProviderLimitKind.UsedUp);

    [TestCase("{\"type\":\"error\",\"error\":{\"type\":\"rate_limit_error\",\"message\":\"Number of request tokens has exceeded your per-minute rate limit\"}}")]
    [TestCase("Rate limit reached for gpt-4o in organization org-x on tokens per min (TPM): Limit 30000. Please try again in 1.5s.")]
    [TestCase("You exceeded your current quota, please check your plan and billing details. Quota id: GenerateRequestsPerMinutePerProjectPerModel. Please retry in 36.5s.")]
    [TestCase("Too many requests")]
    [TestCase("RESOURCE_EXHAUSTED: concurrency limit")]
    [TestCase("Overloaded, retry after 20 seconds")]
    [TestCase("Quota exceeded. Please retry in 59 minutes.")]
    public void A_short_rate_limit_is_rate_limited(string text)
        => ProviderLimit.Classify(text).Should().Be(ProviderLimitKind.RateLimited);

    [TestCase("")]
    [TestCase(null)]
    [TestCase("invalid_request_error: max_tokens: must be less than 8192")]
    [TestCase("file not found: /srv/billing/ledger.rs")]
    [TestCase("could not parse monthly_summary.csv")]
    [TestCase("bad field credit_card")]
    [TestCase("the account is accredited")]
    public void Anything_else_is_not_a_limit(string? text)
        => ProviderLimit.Classify(text).Should().Be(ProviderLimitKind.None);

    // Gemini's per-minute 429: "quota" and "billing" come first, the retry hint and status
    // come after the first 500 characters. Read whole, it is a short rate limit.
    [Test]
    public void Gemini_per_minute_limit_is_rate_limited()
        => ProviderLimit.Classify(GeminiPerMinute).Should().Be(ProviderLimitKind.RateLimited);

    // A 400 or 403 counts only the strong rule: these name a context limit or a schema field.
    [TestCase("Context length limit reached")]
    [TestCase("max_tokens limit reached")]
    [TestCase("tools.0.input_schema: property 'quota' is invalid")]
    [TestCase("tools.1.description: 'Show monthly billing credits' is too long")]
    [TestCase("Rate limit exceeded")]
    public void Strong_only_ignores_weak_words(string text)
        => ProviderLimit.Classify(text, strongOnly: true).Should().Be(ProviderLimitKind.None);

    [TestCase("Your credit balance is too low to access the Anthropic API.")]
    [TestCase("{\"error\":{\"type\":\"insufficient_quota\"}}")]
    public void Strong_only_still_reads_credits(string text)
        => ProviderLimit.Classify(text, strongOnly: true).Should().Be(ProviderLimitKind.UsedUp);

    [Test]
    public void A_lowercase_perday_inside_a_word_is_not_a_window()
        => ProviderLimit.Classify("superday is over limit").Should().Be(ProviderLimitKind.None);

    internal const string GeminiPerMinute =
        "{\"error\":{\"code\":429,\"message\":\"You exceeded your current quota, please check your plan and billing details. "
        + "For more information on this error, head to: https://ai.google.dev/gemini-api/docs/rate-limits. "
        + "To monitor your current usage, head to: https://ai.dev/usage?tab=rate-limit. \\n"
        + "* Quota exceeded for metric: generativelanguage.googleapis.com/generate_content_free_tier_requests, "
        + "limit: 10, model: gemini-2.0-flash\\nPlease retry in 36.5s.\",\"status\":\"RESOURCE_EXHAUSTED\","
        + "\"details\":[{\"@type\":\"type.googleapis.com/google.rpc.QuotaFailure\",\"violations\":[{"
        + "\"quotaMetric\":\"generativelanguage.googleapis.com/generate_content_free_tier_requests\","
        + "\"quotaId\":\"GenerateRequestsPerMinutePerProjectPerModel-FreeTier\"}]},"
        + "{\"@type\":\"type.googleapis.com/google.rpc.RetryInfo\",\"retryDelay\":\"36s\"}]}}";
}
