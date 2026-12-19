using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Text;

namespace Tamma.Core.Tests.Text;

/// <summary>
/// One rule, read the same by the API's reporter and the engine: a failure is the provider's
/// own unless its message starts with one of Tamma's own codes; and which of the provider's
/// failures refuse the account, so it is held out of rotation.
/// </summary>
[TestFixture]
public class ProviderWireTests
{
    [TestCase(null, true)]
    [TestCase("", true)]
    [TestCase("connection reset by peer", true)]
    [TestCase("PROVIDER_ERROR: 503 upstream", true)]
    [TestCase("QUOTA_EXHAUSTED: credits used up", true)]
    [TestCase("ERROR: Your account has been suspended.", true)]
    [TestCase("RESOURCE_EXHAUSTED: quota", true)]
    [TestCase("TENANT_NOT_ENTITLED: no plan", false)]
    [TestCase("SAAS_PROVIDER_NOT_ALLOWED: anthropic", false)]
    [TestCase("BUDGET_EXCEEDED: cap reached", false)]
    [TestCase("AGENT_UNRESOLVED: no prompt", false)]
    [TestCase("LOOP_EXHAUSTED: 40 turns", false)]
    [TestCase("EMPTY_REPLY: nothing", false)]
    [TestCase("CONTENT_VALIDATION_FAILED: bad doc", false)]
    [TestCase("WEAKER_MODEL_ONLY: haiku", false)]
    [TestCase("CONTEXT_TOO_SMALL: 8k", false)]
    public void A_failure_is_the_providers_own_unless_Tamma_decided_it(string? error, bool own)
        => ProviderWire.IsProvidersOwn(error).Should().Be(own);

    [TestCase("PROVIDER_ERROR: Claude Code can't use your Claude subscription, usually because a payment is past due", 403, true)]
    [TestCase("ERROR: Your account has been suspended.", 500, true)]
    [TestCase("PROVIDER_ERROR: {\"error\":{\"type\":\"authentication_error\",\"message\":\"invalid x-api-key\"}}", 401, true)]
    [TestCase("PROVIDER_ERROR: Incorrect API key provided: sk-...abcd.", 401, true)]
    [TestCase("PROVIDER_ERROR: Invalid API key", 403, true)]
    [TestCase("PROVIDER_ERROR: {\"error\":{\"type\":\"authentication_error\",\"message\":\"invalid x-api-key\"}}", 403, true)]
    [TestCase("PROVIDER_ERROR: no access to model claude-opus-4", 401, true)]
    // Gemini's bad or expired key comes with 400; only these exact phrases count at 400.
    [TestCase("PROVIDER_ERROR: {\"error\":{\"code\":400,\"message\":\"API key not valid. Please pass a valid API key.\",\"status\":\"INVALID_ARGUMENT\",\"details\":[{\"@type\":\"type.googleapis.com/google.rpc.ErrorInfo\",\"reason\":\"API_KEY_INVALID\",\"domain\":\"googleapis.com\",\"metadata\":{\"service\":\"generativelanguage.googleapis.com\"}}]}}", 400, true)]
    [TestCase("PROVIDER_ERROR: {\"error\":{\"code\":400,\"message\":\"API key expired. Please renew the API key.\",\"status\":\"INVALID_ARGUMENT\",\"details\":[{\"@type\":\"type.googleapis.com/google.rpc.ErrorInfo\",\"reason\":\"API_KEY_INVALID\",\"domain\":\"googleapis.com\",\"metadata\":{\"service\":\"generativelanguage.googleapis.com\"}}]}}", 400, true)]
    [TestCase("PROVIDER_ERROR: {\"error\":{\"code\":400,\"message\":\"Request contains an invalid argument.\",\"status\":\"INVALID_ARGUMENT\"}}", 400, false)]
    [TestCase("PROVIDER_ERROR: invalid x-api-key", 400, false)]
    // A 403 is a refused key only when it says so: model access, a region or a policy is an
    // ordinary failure of that call, and the rest of the provider keeps working.
    [TestCase("PROVIDER_ERROR: forbidden", 403, false)]
    [TestCase("PROVIDER_ERROR: {\"error\":{\"type\":\"permission_error\",\"message\":\"Your API key does not have access to model claude-opus-4\"}}", 403, false)]
    [TestCase("PROVIDER_ERROR: The model `gpt-5` does not exist or you do not have access to it.", 403, false)]
    [TestCase("PROVIDER_ERROR: unsupported_country_region_territory: Country, region, or territory not supported", 403, false)]
    [TestCase("PROVIDER_ERROR: The request was blocked by the content policy.", 403, false)]
    [TestCase("TENANT_NOT_ENTITLED: payment is past due on the Tamma plan", 403, false)]
    [TestCase("PROVIDER_CREDENTIAL_UNAVAILABLE: no key", 401, false)]
    [TestCase("PROVIDER_ERROR: 503 upstream", 503, false)]
    [TestCase("QUOTA_EXHAUSTED: You've hit your usage limit", 402, false)]
    [TestCase("QUOTA_EXHAUSTED: You've hit your usage limit", 403, false)]
    public void A_refused_account_is_a_sign_in_billing_or_key_refusal_from_the_provider(string error, int status, bool refused)
        => ProviderWire.RefusesAccount(error, status).Should().Be(refused);
}
