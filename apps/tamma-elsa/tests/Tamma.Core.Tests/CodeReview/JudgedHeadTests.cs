using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.CodeReview;

namespace Tamma.Core.Tests.CodeReview;

[TestFixture]
public class JudgedHeadTests
{
    private const string A = "9f2c1a7d4b6e8c05f31a2b4d6e8f0a1c3d5e7f90";
    private const string B = "1111111111111111111111111111111111111111";

    [Test]
    public void TheBranchAtTheJudgedCommit_IsCurrent()
    {
        var r = JudgedHead.Compare(new[] { A, A.ToUpperInvariant(), " " + A }, A);
        r.Status.Should().Be(JudgedHead.Current);
        r.JudgedSha.Should().Be(A);
    }

    [Test]
    public void ABranchThatMoved_IsMoved_AndSaysBothCommits()
    {
        var r = JudgedHead.Compare(new[] { A }, B);
        r.Status.Should().Be(JudgedHead.Moved);
        r.Detail.Should().Contain(A[..12]).And.Contain(B[..12]);
    }

    [Test]
    public void ScanAndReviewOfDifferentCommits_IsMoved_EvenIfOneMatchesTheHead()
    {
        JudgedHead.Compare(new[] { A, B }, B).Status.Should().Be(JudgedHead.Moved);
        JudgedHead.Compare(new[] { A, JudgedHead.Mixed }, A).Status.Should().Be(JudgedHead.Moved);
        JudgedHead.Compare(new[] { JudgedHead.Mixed }, A).Status.Should().Be(JudgedHead.Moved);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("  ")]
    public void AnUnreadableHead_IsUnknown_NeverCurrent(string? head)
        => JudgedHead.Compare(new[] { A }, head).Status.Should().Be(JudgedHead.Unknown);

    [Test]
    public void NothingJudged_IsItsOwnAnswer()
    {
        JudgedHead.Compare(new string?[] { null, "", " " }, A).Status.Should().Be(JudgedHead.NothingJudged);
        JudgedHead.Compare(Array.Empty<string?>(), null).Status.Should().Be(JudgedHead.NothingJudged);
    }

    [Test]
    public void CommonCommit_IsTheOneCommit_OrMixed_OrNull()
    {
        JudgedHead.CommonCommit(new[] { A, A, null, "" }).Should().Be(A);
        JudgedHead.CommonCommit(new[] { A, B }).Should().Be(JudgedHead.Mixed);
        JudgedHead.CommonCommit(new string?[] { null, "" }).Should().BeNull();
    }

    [Test]
    public void Same_NeedsBothSides()
    {
        JudgedHead.Same(A, A.ToUpperInvariant()).Should().BeTrue();
        JudgedHead.Same(A, B).Should().BeFalse();
        JudgedHead.Same(null, A).Should().BeFalse();
        JudgedHead.Same(A, null).Should().BeFalse();
    }
}
