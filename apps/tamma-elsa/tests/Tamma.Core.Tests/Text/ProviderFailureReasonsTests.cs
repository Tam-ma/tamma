using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Text;
using Why = Tamma.Core.Text.ProviderFailureReasons;

namespace Tamma.Core.Tests.Text;

/// <summary>
/// One reason per failed call, from its exact failure code and what was read from the provider's
/// response; and which reasons refuse the account, so it is held out of rotation.
/// </summary>
[TestFixture]
public class ProviderFailureReasonsTests
{
    private static ProviderCallError Read(int status, string body, string? requestId = null) =>
        ProviderCallError.Read("anthropic", status, body, n => n == "request-id" ? requestId : null);

    private static string Reason(ProviderCallError error) =>
        Why.From(error.Limit == ProviderLimitKind.UsedUp ? "QUOTA_EXHAUSTED" : "PROVIDER_ERROR", error);

    [TestCase(null, Why.Failed)]
    [TestCase("PROVIDER_ERROR", Why.Failed)]
    [TestCase("QUOTA_EXHAUSTED", Why.UsedUp)]
    [TestCase("PROVIDER_CREDENTIAL_UNAVAILABLE", Why.NoKey)]
    [TestCase("TENANT_NOT_ENTITLED", Why.TammaDecided)]
    [TestCase("SAAS_PROVIDER_NOT_ALLOWED", Why.TammaDecided)]
    [TestCase("BUDGET_EXCEEDED", Why.TammaDecided)]
    [TestCase("AGENT_UNRESOLVED", Why.TammaDecided)]
    [TestCase("LOOP_EXHAUSTED", Why.TammaDecided)]
    [TestCase("EMPTY_REPLY", Why.TammaDecided)]
    [TestCase("CONTENT_VALIDATION_FAILED", Why.TammaDecided)]
    [TestCase("WEAKER_MODEL_ONLY", Why.TammaDecided)]
    [TestCase("CONTEXT_TOO_SMALL", Why.TammaDecided)]
    public void WithoutAProvidersResponse_TheFailureCodeDecides(string? code, string reason)
        => Why.From(code, null).Should().Be(reason);

    [TestCase("your subscription can't be used: a payment is past due", 403, Why.PaymentPastDue)]
    [TestCase("ERROR: Your account has been suspended.", 500, Why.SubscriptionUnusable)]
    [TestCase("OAuth token has expired. Please obtain a new token.", 400, Why.SignedOut)]
    [TestCase("Not logged in", 400, Why.SignedOut)]
    [TestCase("{\"error\":{\"type\":\"authentication_error\",\"message\":\"invalid x-api-key\"}}", 401, Why.KeyRefused)]
    [TestCase("{\"error\":{\"type\":\"authentication_error\",\"message\":\"invalid x-api-key\"}}", 403, Why.KeyRefused)]
    [TestCase("no access to model claude-opus-4", 401, Why.KeyRefused)]
    [TestCase("", 401, Why.KeyRefused)]
    // Gemini's bad or expired key comes with 400; only these exact phrases count at 400.
    [TestCase("{\"error\":{\"code\":400,\"message\":\"API key not valid. Please pass a valid API key.\"}}", 400, Why.SignedOut)]
    [TestCase("{\"error\":{\"code\":400,\"message\":\"API key expired. Please renew the API key.\"}}", 400, Why.SignedOut)]
    [TestCase("{\"error\":{\"code\":400,\"message\":\"Request contains an invalid argument.\"}}", 400, Why.Failed)]
    [TestCase("invalid x-api-key", 400, Why.Failed)]
    // A 403 is a refused key only when it says so: model access, a region or a policy is an
    // ordinary failure of that call, and the rest of the provider keeps working.
    [TestCase("forbidden", 403, Why.Failed)]
    [TestCase("{\"error\":{\"message\":\"Your API key does not have access to model claude-opus-4\"}}", 403, Why.Failed)]
    [TestCase("unsupported_country_region_territory: not supported", 403, Why.Failed)]
    [TestCase("The request was blocked by the content policy.", 403, Why.Failed)]
    [TestCase("TENANT_NOT_ENTITLED: api key", 403, Why.KeyRefused)]
    [TestCase("overloaded", 503, Why.Failed)]
    [TestCase("Your credit balance is too low to access the API.", 402, Why.UsedUp)]
    [TestCase("Your credit balance is too low to access the API.", 403, Why.UsedUp)]
    // A billing refusal outranks a used-up limit.
    [TestCase("Your credit balance is too low: a payment is past due", 402, Why.PaymentPastDue)]
    public void TheProvidersResponse_GivesTheReason(string body, int status, string reason)
        => Reason(Read(status, body)).Should().Be(reason);

    [Test]
    public void TheRequestId_NeverChangesTheReason()
    {
        Reason(Read(503, "overloaded", "invalid_grant")).Should().Be(Why.Failed);
        Reason(Read(403, "{\"error\":{\"type\":\"authentication_error\"}}", "region")).Should().Be(Why.KeyRefused);
    }

    [TestCase(Why.PaymentPastDue, true)]
    [TestCase(Why.SubscriptionUnusable, true)]
    [TestCase(Why.SignedOut, true)]
    [TestCase(Why.KeyRefused, true)]
    [TestCase(Why.NoKey, false)]
    [TestCase(Why.UsedUp, false)]
    [TestCase(Why.TammaDecided, false)]
    [TestCase(Why.Failed, false)]
    [TestCase("something_new", false)]
    [TestCase(null, false)]
    public void ARefusedAccount_IsABillingSignInOrKeyRefusal(string? reason, bool refused)
        => Why.RefusesAccount(reason).Should().Be(refused);
}
