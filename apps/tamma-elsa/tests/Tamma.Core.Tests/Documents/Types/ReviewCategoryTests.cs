using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Documents.Types;

namespace Tamma.Core.Tests.Documents.Types;

/// <summary>
/// Issue #634 — the review issue category vocabulary matches the Desktop contract
/// (tam-ma/tamma-desktop#350), including <c>safety</c>. Only five categories are
/// waivable; everything else (security, safety, correctness, other, unknown, missing)
/// is protected. Severity fails closed: only an explicit minor or nit is not open.
/// </summary>
[TestFixture]
public class ReviewCategoryTests
{
    [Test]
    public void Known_categories_match_the_desktop_contract_and_include_safety()
    {
        ReviewCategories.Known.Should().Equal(
            "security", "safety", "correctness", "performance", "maintainability",
            "style", "test", "documentation", "other");
    }

    [TestCase("performance")]
    [TestCase("maintainability")]
    [TestCase("style")]
    [TestCase("test")]
    [TestCase("documentation")]
    [TestCase(" Style ")]
    public void Waivable_categories_are_not_protected(string category) =>
        ReviewCategories.IsProtected(category).Should().BeFalse();

    [TestCase("security")]
    [TestCase("safety")]
    [TestCase("correctness")]
    [TestCase("other")]
    [TestCase("sequencing")]
    [TestCase("bug")]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase(null)]
    public void Protected_categories_include_other_unknown_and_missing(string? category) =>
        ReviewCategories.IsProtected(category).Should().BeTrue();

    [TestCase(ReviewSeverity.Critical, true)]
    [TestCase(ReviewSeverity.Major, true)]
    [TestCase(ReviewSeverity.Minor, false)]
    [TestCase(ReviewSeverity.Suggestion, false)]
    [TestCase((ReviewSeverity)99, true)]
    public void Only_minor_and_nit_severities_are_not_open(ReviewSeverity severity, bool open) =>
        severity.IsOpen().Should().Be(open);

    [TestCase("minor", false)]
    [TestCase("nit", false)]
    [TestCase("NIT", false)]
    [TestCase("suggestion", false)]
    [TestCase("style", false)]
    [TestCase("info", false)]
    [TestCase(" minor ", false)]
    [TestCase(" nit ", false)]
    [TestCase("blocking", true)]
    [TestCase("critical", true)]
    [TestCase("major", true)]
    [TestCase("urgent", true)]
    [TestCase("", true)]
    [TestCase(null, true)]
    public void Raw_severity_fails_closed(string? severity, bool open) =>
        ReviewSeverityExtensions.IsOpen(severity).Should().Be(open);

    [TestCase(ReviewSeverity.Major, "safety", true)]
    [TestCase(ReviewSeverity.Critical, "other", true)]
    [TestCase(ReviewSeverity.Major, "", true)]
    [TestCase(ReviewSeverity.Critical, "style", false)]
    [TestCase(ReviewSeverity.Minor, "security", false)]
    public void Red_flag_is_an_open_issue_in_a_protected_category(ReviewSeverity severity, string category, bool redFlag) =>
        new ReviewIssue(severity, category, "d", "f").IsRedFlag().Should().Be(redFlag);

    [Test]
    public void Review_contract_lists_the_category_vocabulary_with_safety()
    {
        var contract = new ReviewDocumentType().RenderContract();
        contract.Should().Contain(string.Join(" | ", ReviewCategories.Known));
    }
}
