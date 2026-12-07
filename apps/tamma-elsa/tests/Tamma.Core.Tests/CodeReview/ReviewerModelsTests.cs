using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.CodeReview;

namespace Tamma.Core.Tests.CodeReview;

/// <summary>Port of Tamma Desktop #503: a review runs on a different model than the author's.</summary>
[TestFixture]
public class ReviewerModelsTests
{
    private static readonly string[] Listed = { "claude-opus-5-5", "claude-sonnet-5-5" };

    [Test]
    public void TheReviewer_SkipsTheAuthorsModel()
        => ReviewerModels.Choose("claude-opus-5-5", Listed).Should().Be(new ReviewerModelChoice("claude-sonnet-5-5", true, true));

    [Test]
    public void TheReviewer_TakesTheBestListedModel_WhenTheAuthorUsedAnother()
        => ReviewerModels.Choose("claude-haiku-4-5", Listed).Should().Be(new ReviewerModelChoice("claude-opus-5-5", true, true));

    [TestCase("claude-opus-5-5[1m]")]
    [TestCase("Claude-Opus-5-5")]
    public void AModelSuffixOrCase_IsStillTheSameModel(string author)
        => ReviewerModels.Choose(author, Listed).Model.Should().Be("claude-sonnet-5-5");

    [Test]
    public void WhenEveryListedModelIsTheAuthors_TheFallbackIsVisible()
        => ReviewerModels.Choose("claude-opus-5-5", new[] { "claude-opus-5-5" })
            .Should().Be(new ReviewerModelChoice(null, false, false), "the review runs on the runner's default and says it is not independent");

    [TestCase(null)]
    [TestCase("")]
    [TestCase("not a model")]
    [TestCase("claude-opus-5-5\n")]
    public void AnUnknownAuthor_GetsTheBestListedModel_AndIndependenceIsUnknown(string? author)
        => ReviewerModels.Choose(author, Listed).Should().Be(new ReviewerModelChoice("claude-opus-5-5", true, null));

    [Test]
    public void TheList_IsReadFromConfiguration_KeepingOnlyModelIds()
    {
        ReviewerModels.Read(" gpt-5 , bad model, claude-sonnet-5-5,gpt-5").Should().Equal("gpt-5", "claude-sonnet-5-5");
        ReviewerModels.Read(null).Should().Equal(ReviewerModels.Defaults);
        ReviewerModels.Read("bad model").Should().Equal(ReviewerModels.Defaults);
    }
}
