using System.Text;
using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Services.Webhooks.Handlers;
using Tamma.Platforms.Abstractions;

namespace Tamma.Api.Tests.Webhooks;

[TestFixture]
public class PrReviewWebhookHandlerTests
{
    private static PlatformWebhookEvent Evt(string action = "submitted", string state = "open", string head = "tamma/42-fix-login", PlatformKind kind = PlatformKind.GitHub, string headRepo = "acme/w")
    {
        var json = JsonSerializer.Serialize(new
        {
            action,
            pull_request = new { number = 7, state, html_url = "https://github.com/acme/w/pull/7", head = new { @ref = head, repo = new { full_name = headRepo } }, @base = new { @ref = "main" } },
            review = new { state = "changes_requested" },
        });
        var bytes = Encoding.UTF8.GetBytes(json);
        return new PlatformWebhookEvent(kind, "pull_request_review", action, WebhookEventCategory.PullRequest, Guid.NewGuid().ToString(),
            "1", "acme/w", Guid.NewGuid(), null, bytes, JsonDocument.Parse(bytes).RootElement);
    }

    [Test]
    public void TryExtract_ReadsASubmittedReviewOnAnOpenTammaPr()
    {
        PrReviewWebhookHandler.TryExtract(Evt(), out var pr).Should().BeTrue();
        pr.PrNumber.Should().Be(7);
        pr.HeadBranch.Should().Be("tamma/42-fix-login");
        pr.BaseBranch.Should().Be("main");
        pr.IssueNumber.Should().Be(42);
        PrReviewWebhookHandler.TryExtract(Evt(head: "adl/9"), out _).Should().BeFalse();
        PrReviewWebhookHandler.TryExtract(Evt(headRepo: "fork/w"), out _).Should().BeFalse();
    }

    [TestCase("edited", "open", "tamma/1")]
    [TestCase("submitted", "closed", "tamma/1")]
    [TestCase("submitted", "open", "feature/login")]
    public void TryExtract_IgnoresEverythingElse(string action, string state, string head)
        => PrReviewWebhookHandler.TryExtract(Evt(action, state, head), out _).Should().BeFalse();

    [Test]
    public void TryExtract_IgnoresOtherPlatforms()
        => PrReviewWebhookHandler.TryExtract(Evt(kind: PlatformKind.GitLab), out _).Should().BeFalse();

    [Test]
    public void IsFor_MatchesRepositoryAndPrNumber()
    {
        PrReviewWebhookHandler.IsFor("""{"repository":"Acme/W","prNumber":"7"}""", "acme/w", 7).Should().BeTrue();
        PrReviewWebhookHandler.IsFor("""{"repository":"acme/w","prNumber":"8"}""", "acme/w", 7).Should().BeFalse();
        PrReviewWebhookHandler.IsFor("""{"repository":"acme/x","prNumber":"7"}""", "acme/w", 7).Should().BeFalse();
        PrReviewWebhookHandler.IsFor("not json", "acme/w", 7).Should().BeFalse();
        PrReviewWebhookHandler.IsFor(null, "acme/w", 7).Should().BeFalse();
    }
}
