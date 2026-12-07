using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.Db;

namespace Tamma.Activities.Tests.Db;

[TestFixture]
public class WaitForDbApprovalActivityTests
{
    [TestCase("approve", "Approve", "approve")]
    [TestCase(" APPROVE ", "Approve", "approve")]
    [TestCase("reject", "Reject", "reject")]
    [TestCase("yes", "Invalid", "invalid")]
    [TestCase("", "Invalid", "invalid")]
    [TestCase(null, "Invalid", "invalid")]
    public void Decision_OnlyApproveOrReject_ElseInvalid(string? decision, string outcome, string normalized)
        => WaitForDbApprovalActivity.Normalize(decision).Should().Be((outcome, normalized));

    [Test]
    public void Bookmark_IsStable_AndCaseInsensitiveOnTheRepository()
    {
        var a = WaitForDbApprovalActivity.BookmarkName("t1", "Acme/App", 7, "id1");
        a.Should().StartWith("db-approval-").And.Contain("-7-");
        WaitForDbApprovalActivity.BookmarkName("t1", "acme/app", 7, "id1").Should().Be(a);
    }

    [Test]
    public void Bookmark_KeepsSimilarRepositories_TenantsAndIssuesApart()
    {
        var a = WaitForDbApprovalActivity.BookmarkName("t1", "acme/my-app", 7, "id1");
        WaitForDbApprovalActivity.BookmarkName("t1", "acme/my_app", 7, "id1").Should().NotBe(a);
        WaitForDbApprovalActivity.BookmarkName("t2", "acme/my-app", 7, "id1").Should().NotBe(a);
        WaitForDbApprovalActivity.BookmarkName("t1", "acme/my-app", 8, "id1").Should().NotBe(a);
        WaitForDbApprovalActivity.BookmarkName("t1", "acme/my-app", 7, "id2").Should().NotBe(a,
            "an answer to an older request on the same issue must not approve a newer one");
    }
}
