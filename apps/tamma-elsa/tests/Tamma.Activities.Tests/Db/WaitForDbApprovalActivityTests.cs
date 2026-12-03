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
        var a = WaitForDbApprovalActivity.BookmarkName("t1", "Acme/App", 7);
        a.Should().StartWith("db-approval-").And.Contain("-7-");
        WaitForDbApprovalActivity.BookmarkName("t1", "acme/app", 7).Should().Be(a);
    }

    [Test]
    public void Bookmark_KeepsSimilarRepositories_TenantsAndIssuesApart()
    {
        var a = WaitForDbApprovalActivity.BookmarkName("t1", "acme/my-app", 7);
        WaitForDbApprovalActivity.BookmarkName("t1", "acme/my_app", 7).Should().NotBe(a);
        WaitForDbApprovalActivity.BookmarkName("t2", "acme/my-app", 7).Should().NotBe(a);
        WaitForDbApprovalActivity.BookmarkName("t1", "acme/my-app", 8).Should().NotBe(a);
    }
}
