using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Acceptance;
using Tamma.Core.Documents.Types;

namespace Tamma.Core.Tests.Acceptance;

/// <summary>A split parent closes only after final acceptance on its own criteria passes.</summary>
[TestFixture]
public class SplitParentAcceptanceTests
{
    [TestCase("accept", true, SplitParentAcceptance.Close)]
    [TestCase("needs_human", true, SplitParentAcceptance.HandOff)]
    [TestCase("gaps", true, SplitParentAcceptance.Fail)]
    [TestCase("error", true, SplitParentAcceptance.Fail)]
    [TestCase("", true, SplitParentAcceptance.Fail)]
    [TestCase(null, true, SplitParentAcceptance.Fail)]
    [TestCase("accept", false, SplitParentAcceptance.Fail)]
    [TestCase("needs_human", false, SplitParentAcceptance.Fail)]
    public void Route_ClosesOnlyARecordedAccept(string? decision, bool recorded, string expected)
        => SplitParentAcceptance.Route(decision, recorded).Should().Be(expected);

    [Test]
    public void ScopeNote_PointsTheVerifierAtTheBaseBranch()
    {
        SplitParentAcceptance.ScopeNote("develop").Should().Contain("`develop`").And.Contain("no single diff");
        SplitParentAcceptance.ScopeNote(null).Should().Contain("`main`");
    }

    [Test]
    public void ErrorComment_IncludesTheReason()
        => SplitParentAcceptance.ErrorComment("the verifier timed out").Should()
            .Contain("tamma:error").And.Contain("the verifier timed out");

    [Test]
    public void IsSplitParent_ReadsTheSplitLabel()
    {
        TriageLabels.IsSplitParent(new[] { "tamma:auto", " TAMMA:SPLIT " }).Should().BeTrue();
        TriageLabels.IsSplitParent(new[] { "tamma:auto", "split" }).Should().BeFalse();
        TriageLabels.IsSplitParent(null).Should().BeFalse();
    }
}
