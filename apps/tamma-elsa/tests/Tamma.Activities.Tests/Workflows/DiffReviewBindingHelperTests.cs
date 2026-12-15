using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Documents.Types;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 41-17A — the pure core of the <c>diff-review</c> binding: the diff subject, the review's own
/// resume key, the context it reads, and the typed verdict it reports.
/// </summary>
[TestFixture]
public class DiffReviewBindingHelperTests
{
    // ── the subject the reviewer must echo ───────────────────────────

    [TestCase(42, null)]
    [TestCase(0, "9f2c1ab")]
    [TestCase(42, "9f2c1ab")]
    public void TheSubject_IsADiffSubject_TheReviewValidatorAccepts(int prNumber, string? sha)
    {
        var subject = DiffReviewBindingHelper.BuildSubjectJson("acme/shop", prNumber, sha);

        var review = $$"""{"subject":{{subject}},"decision":"approve","summary":"clean","issues":[]}""";
        using var doc = JsonDocument.Parse(review);
        new ReviewDocumentType().Validate(doc.RootElement).IsValid.Should().BeTrue();

        using var s = JsonDocument.Parse(subject);
        s.RootElement.GetProperty("kind").GetString().Should().Be("diff");
        s.RootElement.GetProperty("repository").GetString().Should().Be("acme/shop");
        s.RootElement.TryGetProperty("prNumber", out _).Should().Be(prNumber > 0);
        s.RootElement.TryGetProperty("commitSha", out _).Should().Be(sha is not null);
    }

    [TestCase("", 42, null, "abc", "repository")]
    [TestCase("acme/shop", 0, null, "abc", "prNumber or commitSha")]
    [TestCase("acme/shop", 0, "  ", "abc", "prNumber or commitSha")]
    [TestCase("acme/shop", 42, null, "", "diff")]
    [TestCase("acme/shop", 42, null, "   ", "diff")]
    public void AnIncompleteSubjectOrNoDiff_IsNamed_BeforeAnyModelCall(
        string repository, int prNumber, string? sha, string diff, string missing)
        => DiffReviewBindingHelper.DescribeMissingInput(repository, prNumber, sha, diff)
            .Should().Contain(missing);

    [Test]
    public void ACompleteSubjectWithADiff_IsNotAFailure()
        => DiffReviewBindingHelper.DescribeMissingInput("acme/shop", 42, null, "diff --git a/x b/x").Should().BeEmpty();

    // ── the review's own resume key ──────────────────────────────────

    [Test]
    public void TheResumeKey_IsPerChange_NotPerIssue()
    {
        DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 42, null).Should().Be("acme/shop#pr-42#diff-review");
        DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 42, "9F2C1AB").Should().Be("acme/shop#pr-42@9f2c1ab#diff-review");
        DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 0, "9f2c1ab").Should().Be("acme/shop@9f2c1ab#diff-review");
    }

    [Test]
    public void TwoPullRequests_OrTwoPushes_NeverShareAKey()
    {
        var keys = new[]
        {
            DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 42, null),
            DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 43, null),
            DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 42, "aaaa111"),
            DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 42, "bbbb222"),
            DiffReviewBindingHelper.LifecycleIssueId("acme/other", 42, null),
            DiffReviewBindingHelper.LifecycleIssueId("http://gitea:3000/acme/shop", 42, null),
        };
        keys.Should().OnlyHaveUniqueItems();
    }

    [Test]
    public void OneRepository_WrittenTwoWays_IsOneKey()
        => DiffReviewBindingHelper.LifecycleIssueId("https://github.com/Acme/Shop.git", 42, null)
            .Should().Be(DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 42, null));

    // ── the context it reads ─────────────────────────────────────────

    [Test]
    public void TheContext_LabelsEachAcceptedDocument_AndIsEmptyWithoutThem()
    {
        DiffReviewBindingHelper.BuildContext("""{"criteria":[1]}""", """{"tasks":[1]}""")
            .Should().Contain("## Accepted Acceptance Criteria").And.Contain("## Accepted Plan")
            .And.Contain("\"criteria\"").And.Contain("\"tasks\"");
        DiffReviewBindingHelper.BuildContext("", "{}").Should().BeEmpty();
        DiffReviewBindingHelper.BuildContext(null, null).Should().BeEmpty();
    }

    [Test]
    public void TheParent_IsTheCriteria_ElseThePlan_ElseNone()
    {
        DiffReviewBindingHelper.ChooseParentDocumentId("c1", "p1").Should().Be("c1");
        DiffReviewBindingHelper.ChooseParentDocumentId("", "p1").Should().Be("p1");
        DiffReviewBindingHelper.ChooseParentDocumentId(null, null).Should().BeEmpty();
    }

    [Test]
    public void AFailedRead_IsNamed_AnAbsentDocumentIsNot()
    {
        DiffReviewBindingHelper.DescribeReadFailure(false, "", false, "").Should().BeEmpty();
        DiffReviewBindingHelper.DescribeReadFailure(true, "store down", false, "")
            .Should().Contain("acceptance criteria").And.Contain("store down").And.Contain("No review was written");
        DiffReviewBindingHelper.DescribeReadFailure(false, "", true, "")
            .Should().Contain("plan").And.Contain("unknown read error");
    }

    // ── the typed verdict ────────────────────────────────────────────

    [Test]
    public void TheVerdict_CountsIssues_AndBlockingOnes()
    {
        const string review =
            """{"subject":{"kind":"diff","repository":"acme/shop","prNumber":42},"decision":"request-changes","summary":"s","issues":[{"severity":"critical","category":"security","description":"a","suggestedFix":"f"},{"severity":"minor","category":"style","description":"b","suggestedFix":"f"}]}""";

        var verdict = DiffReviewBindingHelper.ReadVerdict(review);

        verdict.Decision.Should().Be("request-changes");
        verdict.IssueCount.Should().Be(2);
        verdict.BlockingCount.Should().Be(1);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("not json")]
    [TestCase("[]")]
    [TestCase("""{"decision":7,"issues":"x"}""")]
    public void AnUnreadableReview_GivesAnEmptyVerdict_NeverAThrow(string? json)
    {
        var verdict = DiffReviewBindingHelper.ReadVerdict(json);
        verdict.Decision.Should().BeEmpty();
        verdict.IssueCount.Should().Be(0);
        verdict.BlockingCount.Should().Be(0);
    }

    [Test]
    public void TheVerdictData_CarriesTheDecision_TheCounts_AndTheChange()
    {
        using var data = JsonDocument.Parse(DiffReviewBindingHelper.BuildVerdictDataJson(
            ("approve", 1, 0), 42, "9f2c1ab"));
        data.RootElement.GetProperty("decision").GetString().Should().Be("approve");
        data.RootElement.GetProperty("issueCount").GetInt32().Should().Be(1);
        data.RootElement.GetProperty("blockingCount").GetInt32().Should().Be(0);
        data.RootElement.GetProperty("prNumber").GetInt32().Should().Be(42);
        data.RootElement.GetProperty("commitSha").GetString().Should().Be("9f2c1ab");
    }

    [Test]
    public void TheReview_IsProjectedAsAnObject_OrEmpty()
    {
        DiffReviewBindingHelper.ProjectReview("""{"decision":"approve"}""").Should().Be("""{"decision":"approve"}""");
        DiffReviewBindingHelper.ProjectReview("[1]").Should().Be("{}");
        DiffReviewBindingHelper.ProjectReview(null).Should().Be("{}");
    }
}
