using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Services.Git;
using Tamma.Platforms.Abstractions.Models;

namespace Tamma.Api.Tests.Git;

[TestFixture]
public class ReviewFeedbackPolicyTests
{
    [TestCase("coderabbitai[bot]", true)]
    [TestCase("CodeRabbitAI", true)]
    [TestCase("copilot-pull-request-reviewer[bot]", true)]
    [TestCase("dependabot[bot]", false)]
    [TestCase("alice", false)]
    [TestCase(null, false)]
    public void IsKnownBot(string? login, bool expected) => ReviewFeedbackPolicy.IsKnownBot(login).Should().Be(expected);

    private static ReviewThreadComment C(string login, bool bot = false) => new("c1", "body", login, bot, "MEMBER", DateTimeOffset.UtcNow);

    [Test]
    public void IsOpen_SkipsResolvedOutdatedAndEmptyThreads()
    {
        ReviewFeedbackPolicy.IsOpen(new ReviewThread("t", false, false, "a.cs", 1, new[] { C("alice") })).Should().BeTrue();
        ReviewFeedbackPolicy.IsOpen(new ReviewThread("t", true, false, "a.cs", 1, new[] { C("alice") })).Should().BeFalse();
        ReviewFeedbackPolicy.IsOpen(new ReviewThread("t", false, true, "a.cs", 1, new[] { C("alice") })).Should().BeFalse();
        ReviewFeedbackPolicy.IsOpen(new ReviewThread("t", false, false, "a.cs", 1, Array.Empty<ReviewThreadComment>())).Should().BeFalse();
    }

    [Test]
    public void ToDto_MarksBotThreadsByTheirFirstComment()
    {
        var dto = ReviewFeedbackPolicy.ToDto(new ReviewThread("t", false, false, "a.cs", 3, new[] { C("coderabbitai[bot]", bot: true), C("alice") }));
        dto.IsBot.Should().BeTrue();
        dto.Comments.Should().HaveCount(2);
        ReviewFeedbackPolicy.ToDto(new ReviewThread("t", false, false, "a.cs", 3, new[] { C("alice"), C("coderabbitai[bot]", bot: true) }))
            .IsBot.Should().BeFalse();
    }

    [Test]
    public void ChangesRequestedBy_UsesEachPersonsLatestDecidingReview()
    {
        var t0 = DateTimeOffset.UtcNow;
        var reviews = new[]
        {
            new PullRequestReview("alice", false, PullRequestReviewStates.ChangesRequested, t0),
            new PullRequestReview("alice", false, PullRequestReviewStates.Commented, t0.AddMinutes(1)),
            new PullRequestReview("bob", false, PullRequestReviewStates.ChangesRequested, t0),
            new PullRequestReview("bob", false, PullRequestReviewStates.Approved, t0.AddMinutes(2)),
            new PullRequestReview("coderabbitai[bot]", true, PullRequestReviewStates.ChangesRequested, t0),
        };

        ReviewFeedbackPolicy.ChangesRequestedBy(reviews).Should().Equal("alice");
    }
}
