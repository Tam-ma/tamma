using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using NUnit.Framework;

namespace Tamma.Api.Tests.Runner;

/// <summary>
/// The runner channel's two anonymous routes (<c>POST /api/runner/channel/session</c> and the
/// <c>/api/runner/channel</c> socket) have their own rate limit. They used to share the
/// GitHub/Stripe webhook budget, so a flood of channel requests (or a reconnect burst after a
/// restart) would have answered GitHub's and Stripe's webhooks with 429.
/// </summary>
[TestFixture]
public class RunnerChannelRateLimitTests
{
    [Test]
    public async Task ChannelRequests_OverTheirLimit_Get429_AndTheWebhooksStillAnswer()
    {
        using var root = new SaasTestFactory();
        using var factory = root.WithWebHostBuilder(b => b.UseSetting("RateLimits:RunnerChannel", "3"));
        using var client = factory.CreateClient();

        for (var i = 0; i < 3; i++)
        {
            var ok = await client.GetAsync("/api/runner/channel");
            ok.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests, $"request {i + 1} is within the limit of 3");
        }

        (await client.GetAsync("/api/runner/channel")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await client.PostAsync("/api/runner/channel/session", Json("{}"))).StatusCode
            .Should().Be(HttpStatusCode.TooManyRequests, "the session route shares the channel's budget");

        var webhook = await client.PostAsync("/api/github/webhooks", Json("""{"action":"ping"}"""));
        webhook.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests,
            "the webhooks keep their own budget whatever the channel does");
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
}
