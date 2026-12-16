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

    private const string DiffA = "diff --git a/x b/x\n+one";
    private const string DiffB = "diff --git a/x b/x\n+two";

    [Test]
    public void TheResumeKey_IsPerChange_NotPerIssue()
    {
        var digest = DiffReviewBindingHelper.DiffDigest(DiffA);
        DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 42, "9F2C1AB", DiffA).Should().Be($"acme/shop#pr-42@9f2c1ab@{digest}#diff-review");
        DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 0, "9f2c1ab", DiffA).Should().Be($"acme/shop@9f2c1ab@{digest}#diff-review");
        DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 42, null, DiffA)
            .Should().MatchRegex("^acme/shop#pr-42@diff-[0-9a-f]{16}#diff-review$",
                "without a commit the diff itself names the change");
    }

    [Test]
    public void WithoutACommit_ADifferentDiff_IsADifferentReview()
    {
        // Review of #754: two submissions for PR #42 without a commitSha shared one key, so a changed
        // diff re-read the earlier approval with no model call.
        DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 42, null, DiffB)
            .Should().NotBe(DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 42, null, DiffA));
        DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 42, "", DiffA)
            .Should().Be(DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 42, null, DiffA),
                "the same diff is the same review");
        DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 42, null, DiffA.Replace("\n", "\r\n"))
            .Should().Be(DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 42, null, DiffA),
                "line endings do not change the diff");
    }

    [Test]
    public void WithTheSameCommit_ADifferentDiff_IsADifferentReview()
    {
        // Re-review of #754: retargeting a pull request to another base branch changes its diff but
        // keeps its head commit, so a key of commit alone handed the new diff the old approval.
        DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 42, "9f2c1ab", DiffB)
            .Should().NotBe(DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 42, "9f2c1ab", DiffA));
        DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 0, "9f2c1ab", DiffB)
            .Should().NotBe(DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 0, "9f2c1ab", DiffA));
    }

    [Test]
    public void TwoPullRequests_OrTwoPushes_NeverShareAKey()
    {
        var keys = new[]
        {
            DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 42, null, DiffA),
            DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 43, null, DiffA),
            DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 42, "aaaa111", DiffA),
            DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 42, "bbbb222", DiffA),
            DiffReviewBindingHelper.LifecycleIssueId("acme/other", 42, null, DiffA),
            DiffReviewBindingHelper.LifecycleIssueId("http://gitea:3000/acme/shop", 42, null, DiffA),
        };
        keys.Should().OnlyHaveUniqueItems();
    }

    [Test]
    public void OneRepository_WrittenTwoWays_IsOneKey()
        => DiffReviewBindingHelper.LifecycleIssueId("https://github.com/Acme/Shop.git", 42, null, DiffA)
            .Should().Be(DiffReviewBindingHelper.LifecycleIssueId("acme/shop", 42, null, DiffA));

    // ── an accepted review is checked before it is reported ──────────

    private const string GoodReview =
        """{"subject":{"kind":"diff","repository":"acme/shop","prNumber":42},"decision":"approve","summary":"fine","issues":[]}""";

    private static string Context => DiffReviewBindingHelper.BuildValidationContext("acme/shop", 42, null);

    [Test]
    public void AnAcceptedReview_WithAnIdABodyAndTheRightSubject_IsReportable()
        => DiffReviewBindingHelper.DescribeAcceptedReviewProblem(Guid.NewGuid().ToString(), GoodReview, Context)
            .Should().BeEmpty();

    [TestCase(null, "document id")]
    [TestCase("", "document id")]
    [TestCase("00000000-0000-0000-0000-000000000000", "document id")]
    [TestCase("not-a-guid", "document id")]
    public void AnAcceptedReview_WithoutARealId_IsNotReportable(string? id, string named)
        => DiffReviewBindingHelper.DescribeAcceptedReviewProblem(id, GoodReview, Context).Should().Contain(named);

    [TestCase(null)]
    [TestCase("")]
    [TestCase("{}")]
    [TestCase("not json")]
    [TestCase("[1]")]
    public void AnAcceptedReview_WithoutABody_IsNotReportable(string? body)
        => DiffReviewBindingHelper.DescribeAcceptedReviewProblem(Guid.NewGuid().ToString(), body, Context)
            .Should().Contain("body");

    [TestCase("""{"subject":{"kind":"diff","repository":"acme/shop","prNumber":42},"decision":"approve","summary":"fine","issues":null}""")]
    [TestCase("""{"subject":{"kind":"diff","repository":"acme/shop","prNumber":42},"decision":"approve","summary":"fine"}""")]
    [TestCase("""{"subject":{"kind":"diff","repository":"acme/shop","prNumber":42},"decision":"approve","summary":"fine","issues":{}}""")]
    public void AnAcceptedReview_WithoutAnIssuesList_IsNotReportable(string body)
        => DiffReviewBindingHelper.DescribeAcceptedReviewProblem(Guid.NewGuid().ToString(), body, Context)
            .Should().Contain("issues list", "a null or missing list would read as zero issues");

    [Test]
    public void AnAcceptedReview_WithAnIssueWithoutASeverity_IsNotReportable()
        // Review of #754 round 4 (finding 4): the verdict counts blocking issues by severity, so an
        // issue without one would be counted as not blocking.
        => DiffReviewBindingHelper.DescribeAcceptedReviewProblem(Guid.NewGuid().ToString(),
                """{"subject":{"kind":"diff","repository":"acme/shop","prNumber":42},"decision":"request-changes","summary":"one to fix","issues":[{"category":"security","description":"SQL built from input","suggestedFix":"bind it"}]}""",
                Context)
            .Should().Contain(ReviewDocumentType.IssueMissingSeverity);

    [Test]
    public void AnAcceptedReview_OfAnotherChange_IsNotReportable()
        => DiffReviewBindingHelper.DescribeAcceptedReviewProblem(
                Guid.NewGuid().ToString(), GoodReview.Replace("\"prNumber\":42", "\"prNumber\":41"), Context)
            .Should().Contain("SUBJECT_MISMATCH");

    // ── lineage on re-entry ──────────────────────────────────────────

    [Test]
    public void OnReEntry_TheParent_IsTheStoredOne_NotTheCurrentCriteria()
    {
        var stored = Guid.NewGuid();
        DiffReviewBindingHelper.ReadStoredParent($$"""{"id":"{{Guid.NewGuid()}}","parentDocumentId":"{{stored}}"}""")
            .Should().Be(stored.ToString());
        DiffReviewBindingHelper.ReadStoredParent($$"""{"id":"{{Guid.NewGuid()}}","parentDocumentId":null}""")
            .Should().BeEmpty("a review accepted with no parent has none, whatever the criteria are now");
        DiffReviewBindingHelper.ReadStoredParent("""{"id":"x"}""").Should().BeEmpty();
        DiffReviewBindingHelper.ReadStoredParent("").Should().BeEmpty();
        DiffReviewBindingHelper.ReadStoredParent("nope").Should().BeEmpty();
    }

    // ── the change is a queryable tag ────────────────────────────────

    [Test]
    public void TheEventTags_NameThePullRequest_AndTheCommit()
    {
        using (var tags = JsonDocument.Parse(DiffReviewBindingHelper.BuildChangeTagsJson(42, "9F2C1AB")))
        {
            tags.RootElement.GetProperty("prNumber").GetString().Should().Be("42");
            tags.RootElement.GetProperty("commitSha").GetString().Should().Be("9f2c1ab");
        }
        using (var tags = JsonDocument.Parse(DiffReviewBindingHelper.BuildChangeTagsJson(0, "9f2c1ab")))
            tags.RootElement.TryGetProperty("prNumber", out _).Should().BeFalse();
    }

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
