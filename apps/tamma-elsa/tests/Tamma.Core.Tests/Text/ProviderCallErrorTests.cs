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
    [TestCase("Sun, 03 Jan 2027 03:04:05 GMT", "", 366 * 86400d)]
    [TestCase("Mon, 04 Jan 2027 03:04:05 GMT", "", null)]
    [TestCase("Fri, 31 Dec 9999 23:59:59 GMT", "", null)]
    [TestCase("Fri, 02 Jan 2026 03:04:05 GMT", "", null)]
    [TestCase(null, "Usage limit reached, resets at 2026-01-05T03:04:05Z", 3 * 86400d)]
    public void TheResetTimeIsParsed(string? retryAfter, string body, double? seconds)
    {
        var error = retryAfter is null ? Read(429, body) : Read(429, body, ("retry-after", retryAfter));
        error.ResetsAt.Should().Be(seconds is { } s ? Now.AddSeconds(s) : null);
    }
}
