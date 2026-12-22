using System.Net;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Text;

namespace Tamma.Core.Tests.Text;

/// <summary>A provider's error body is read once and only parsed values leave it.</summary>
[TestFixture]
public class ProviderCallErrorTests
{
    private const string Marker = "MARKER-7f3a";
    private static readonly DateTimeOffset Now = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private static ProviderCallError Read(int status, string body, params (string Name, string Value)[] headers) =>
        ProviderCallError.Read("anthropic", status, body, n => headers.FirstOrDefault(h => h.Name == n).Value, Now);

    [TestCase("{\"type\":\"error\",\"error\":{\"type\":\"rate_limit_error\",\"message\":\"MARKER-7f3a\"}}", "rate_limit_error")]
    [TestCase("{\"error\":{\"message\":\"MARKER-7f3a\",\"type\":\"requests\",\"code\":\"rate_limit_exceeded\"}}", "rate_limit_exceeded")]
    [TestCase("[{\"error\":{\"code\":429,\"message\":\"MARKER-7f3a\",\"status\":\"RESOURCE_EXHAUSTED\"}}]", "RESOURCE_EXHAUSTED")]
    [TestCase("{\"error\":{\"type\":\"MARKER-7f3a\",\"code\":\"MARKER-7f3a\",\"status\":\"MARKER-7f3a\"}}", null)]
    [TestCase("{\"error\":\"MARKER-7f3a\"}", null)]
    [TestCase("event: error\ndata: {\"error\":{\"message\":\"MARKER-7f3a\"}}\n\n", null)]
    [TestCase("MARKER-7f3a", null)]
    [TestCase("", null)]
    public void OnlyAKnownCodeLeavesTheBody(string body, string? code)
    {
        var error = Read(429, body);
        error.Code.Should().Be(code);
        error.ToString().Should().NotContain(Marker, "the record prints every value it holds");
        error.Message.Should().StartWith("Provider anthropic answered HTTP 429");
    }

    [Test]
    public void TheRequestIdComesFromTheHeaders_AndOnlyInAnIdsShape()
    {
        Read(500, "", ("request-id", "req_01A-b")).RequestId.Should().Be("req_01A-b");
        Read(500, "", ("x-request-id", "abc")).RequestId.Should().Be("abc");
        Read(500, "", ("request-id", "free text")).RequestId.Should().BeNull();
        Read(500, "").RequestId.Should().BeNull();
    }

    [TestCase("30", "", 30)]
    [TestCase("Fri, 02 Jan 2026 03:05:05 GMT", "", 60)]
    [TestCase(null, "[{\"error\":{\"details\":[{\"retryDelay\":\"36s\"}]}}]", 36)]
    [TestCase(null, "Please try again in 1.5s.", 1.5)]
    [TestCase(null, "no time", null)]
    [TestCase("soon", "", null)]
    [TestCase("-5", "", null)]
    [TestCase("1e300", "", null)]
    public void TheResetTimeIsParsed(string? retryAfter, string body, double? seconds)
    {
        var error = retryAfter is null ? Read(429, body) : Read(429, body, ("retry-after", retryAfter));
        error.ResetsAt.Should().Be(seconds is { } s ? Now.AddSeconds(s) : null);
    }

    // The engine and the provider-problem reporter read the failure's message with these rules.
    // Tamma's sentence must give them the same answer the provider's own text gave.
    private static readonly string[] Bodies =
    {
        "{\"error\":{\"type\":\"insufficient_quota\"}}",
        "Your credit balance is too low to access the API.",
        "Rate limit reached on tokens per min (TPM). Please try again in 1.5s.",
        "overloaded",
        "Context length limit reached",
        "billing account is disabled for this key",
        "{\"error\":{\"type\":\"authentication_error\",\"message\":\"invalid x-api-key\"}}",
        "{\"error\":{\"type\":\"authentication_error\",\"message\":\"this model is not open to you\"}}",
        "{\"error\":{\"type\":\"billing_error\",\"message\":\"not in your region\"}}",
        "{\"error\":{\"type\":\"permission_error\",\"message\":\"no access to this model\"}}",
        "{\"error\":{\"type\":\"permission_error\",\"message\":\"denied\"}}",
        "{\"error\":{\"code\":\"content_policy_violation\",\"message\":\"the content policy\"}}",
        "{\"error\":{\"code\":\"unsupported_country_region_territory\"}}",
        "{\"error\":{\"code\":\"invalid_api_key\",\"message\":\"Incorrect API key provided\"}}",
        "a payment is past due",
        "your subscription has expired",
        "Your authentication token has been invalidated. Please try signing in again.",
        "Not logged in",
        "API key not valid. Please pass a valid API key.",
        "model not found",
        "",
    };

    [Test]
    public void TheEnginesReadersAnswerTheSameAsForTheProvidersText(
        [ValueSource(nameof(Bodies))] string body, [Values(400, 401, 402, 403, 404, 429, 500, 503)] int status)
    {
        var error = Read(status, body);
        var code = error.Limit == ProviderLimitKind.UsedUp ? ProviderWire.QuotaExhausted : "PROVIDER_ERROR";
        var before = $"{code}: Anthropic API error {status}: {body}";
        var after = $"{code}: {error.Message}";

        ProviderWire.IsProvidersOwn(after).Should().BeTrue();
        AccountRefusal.Classify(after).Should().Be(AccountRefusal.Classify(before));
        ProviderWire.RefusesAccount(after, status).Should().Be(ProviderWire.RefusesAccount(before, status));
    }

    // The JSON reader's own exception quotes the text it stopped at.
    [TestCase("text MARKER-7f3a")]
    [TestCase("false MARKER-7f3a")]
    [TestCase("nope MARKER-7f3a")]
    [TestCase("data: {\"error\":\"MARKER-7f3a\"}")]
    [TestCase("")]
    public async Task AReplyThatIsNotJson_ThrowsWithoutItsText(string body)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        var act = async () => await ProviderReply.ReadJsonAsync(response);
        var thrown = (await act.Should().ThrowAsync<InvalidDataException>()).Which;
        thrown.ToString().Should().NotContain(Marker).And.Contain("HTTP 200");
        thrown.InnerException.Should().BeNull();
    }
}
