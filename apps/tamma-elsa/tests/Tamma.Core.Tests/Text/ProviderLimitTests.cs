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
    public void A_used_up_limit_is_used_up(string text)
        => ProviderLimit.Classify(text).Should().Be(ProviderLimitKind.UsedUp);

    [TestCase("{\"type\":\"error\",\"error\":{\"type\":\"rate_limit_error\",\"message\":\"Number of request tokens has exceeded your per-minute rate limit\"}}")]
    [TestCase("Rate limit reached for gpt-4o in organization org-x on tokens per min (TPM): Limit 30000. Please try again in 1.5s.")]
    [TestCase("You exceeded your current quota, please check your plan and billing details. Quota id: GenerateRequestsPerMinutePerProjectPerModel. Please retry in 36.5s.")]
    [TestCase("Too many requests")]
    [TestCase("RESOURCE_EXHAUSTED: concurrency limit")]
    [TestCase("Overloaded, retry after 20 seconds")]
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
}
