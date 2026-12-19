using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Text;

namespace Tamma.Core.Tests.Text;

/// <summary>
/// Port of tamma-desktop's billing and sign-in refusals (<c>harness::account_refusal</c>): a
/// provider that refuses the account for a payment past due, an unusable subscription or a lost
/// sign-in fails again on every call, so the account counts as unavailable at once.
/// </summary>
[TestFixture]
public class AccountRefusalTests
{
    [TestCase("Claude Code can't use your Claude subscription, usually because a payment is past due · Pay or renew at https://claude.ai/settings/billing (if you just paid, try again shortly), or use an Anthropic API key instead", AccountRefusalKind.BillingPastDue)]
    [TestCase("Your OpenCode Go subscription is inactive. Payment was declined.", AccountRefusalKind.BillingPastDue)]
    [TestCase("Your organization has been disabled.", AccountRefusalKind.SubscriptionUnusable)]
    [TestCase("{\"error\":{\"code\":\"oauth_not_allowed_for_organization\"}}", AccountRefusalKind.SubscriptionUnusable)]
    [TestCase("unexpected status 402 Payment Required: {\"detail\":{\"code\":\"deactivated_workspace\"}}", AccountRefusalKind.SubscriptionUnusable)]
    [TestCase("To use Codex with your ChatGPT plan, upgrade to Plus: https://openai.com/chatgpt/pricing.", AccountRefusalKind.SubscriptionUnusable)]
    [TestCase("Your ChatGPT subscription has expired. Renew it to keep using Codex.", AccountRefusalKind.SubscriptionUnusable)]
    [TestCase("Your current account is not eligible for Gemini Code Assist.", AccountRefusalKind.SubscriptionUnusable)]
    [TestCase("Your membership has expired. Renew to continue.", AccountRefusalKind.SubscriptionUnusable)]
    [TestCase("Your Pro plan has ended.", AccountRefusalKind.SubscriptionUnusable)]
    [TestCase("Your subscription has been cancelled.", AccountRefusalKind.SubscriptionUnusable)]
    [TestCase("Your account has been suspended. Contact support.", AccountRefusalKind.SubscriptionUnusable)]
    [TestCase("OAuth token has expired. Please obtain a new token or refresh your existing token.", AccountRefusalKind.SignInExpired)]
    [TestCase("Your access token could not be refreshed because your refresh token was already used. Please log out and sign in again.", AccountRefusalKind.SignInExpired)]
    [TestCase("Invalid API key · Please run /login", AccountRefusalKind.NotSignedIn)]
    [TestCase("Not logged in · Please run /login", AccountRefusalKind.NotSignedIn)]
    [TestCase("ProviderAuthError: No credentials found for provider opencode", AccountRefusalKind.NotSignedIn)]
    [TestCase("Login required. Please sign in to continue.", AccountRefusalKind.NotSignedIn)]
    [TestCase("Your authentication token has been invalidated. Please try signing in again.", AccountRefusalKind.SignInExpired)]
    [TestCase("unexpected status 401 Unauthorized: Missing bearer or basic authentication in header", AccountRefusalKind.NotSignedIn)]
    // Gemini answers a bad or expired key with HTTP 400 INVALID_ARGUMENT (reason API_KEY_INVALID).
    [TestCase("{\"error\":{\"code\":400,\"message\":\"API key not valid. Please pass a valid API key.\",\"status\":\"INVALID_ARGUMENT\",\"details\":[{\"@type\":\"type.googleapis.com/google.rpc.ErrorInfo\",\"reason\":\"API_KEY_INVALID\",\"domain\":\"googleapis.com\",\"metadata\":{\"service\":\"generativelanguage.googleapis.com\"}}]}}", AccountRefusalKind.NotSignedIn)]
    [TestCase("{\"error\":{\"code\":400,\"message\":\"API key expired. Please renew the API key.\",\"status\":\"INVALID_ARGUMENT\",\"details\":[{\"@type\":\"type.googleapis.com/google.rpc.ErrorInfo\",\"reason\":\"API_KEY_INVALID\",\"domain\":\"googleapis.com\",\"metadata\":{\"service\":\"generativelanguage.googleapis.com\"}}]}}", AccountRefusalKind.SignInExpired)]
    [TestCase("[GoogleGenerativeAI Error]: Error fetching from https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-pro:generateContent: [400 Bad Request] API key not valid. Please pass a valid API key. [{\"@type\":\"type.googleapis.com/google.rpc.ErrorInfo\",\"reason\":\"API_KEY_INVALID\",\"domain\":\"googleapis.com\"}]", AccountRefusalKind.NotSignedIn)]
    public void A_billing_or_sign_in_refusal_is_read_as_one(string text, AccountRefusalKind kind)
        => AccountRefusal.Classify(text).Should().Be(kind);

    [TestCase("RESOURCE_EXHAUSTED (code 429): Individual quota reached. Please upgrade your subscription to increase your limits. Resets in 20h44m38s.")]
    [TestCase("OpenCode Go weekly usage limit reached. Switch to a free model, or turn on Extra Usage on the Go page in OpenCode Console to keep going.")]
    [TestCase("You've hit your usage limit. Upgrade to Pro or try again in 2 days 4 hours.")]
    [TestCase("Your credit balance is too low to access the Anthropic API. Please go to Plans & Billing to upgrade or purchase credits.")]
    [TestCase("{\"error\":{\"type\":\"insufficient_quota\",\"message\":\"You exceeded your current quota, please check your plan and billing details.\"}}")]
    [TestCase("Too many requests")]
    [TestCase("Your plan has ended its monthly allotment. Usage resets on Jan 1.")]
    [TestCase("token invalid")]
    [TestCase("SyntaxError: Unexpected token invalid in JSON at position 0")]
    [TestCase("connection reset by peer")]
    [TestCase("{\"error\":{\"code\":400,\"message\":\"Request contains an invalid argument.\",\"status\":\"INVALID_ARGUMENT\"}}")]
    [TestCase("Invalid argument: the api key field is missing a value for the tool config")]
    [TestCase("")]
    [TestCase(null)]
    public void Running_out_or_any_other_failure_is_no_refusal(string? text)
        => AccountRefusal.Classify(text).Should().Be(AccountRefusalKind.None);

    /// <summary>Every error text the limit reader is tested on (ProviderLimitTests), so a limit,
    /// a rate limit or an ordinary failure is never read as the account being refused.</summary>
    private static IEnumerable<string> LimitTexts() =>
        typeof(ProviderLimitTests).GetMethods()
            .SelectMany(m => m.GetCustomAttributes(typeof(TestCaseAttribute), false).Cast<TestCaseAttribute>())
            .SelectMany(a => a.Arguments.OfType<string>())
            .Distinct();

    [TestCaseSource(nameof(LimitTexts))]
    public void No_limit_error_is_a_refusal(string text)
        => AccountRefusal.Classify(text).Should().Be(AccountRefusalKind.None);

    [Test]
    public void Only_payment_and_subscription_refusals_are_billing()
    {
        AccountRefusal.IsBilling(AccountRefusalKind.BillingPastDue).Should().BeTrue();
        AccountRefusal.IsBilling(AccountRefusalKind.SubscriptionUnusable).Should().BeTrue();
        AccountRefusal.IsBilling(AccountRefusalKind.SignInExpired).Should().BeFalse();
        AccountRefusal.IsBilling(AccountRefusalKind.NotSignedIn).Should().BeFalse();
        AccountRefusal.IsBilling(AccountRefusalKind.None).Should().BeFalse();
    }
}
