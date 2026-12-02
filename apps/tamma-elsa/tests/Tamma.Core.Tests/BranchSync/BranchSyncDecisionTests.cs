using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.BranchSync;

namespace Tamma.Core.Tests.BranchSync;

[TestFixture]
public class BranchSyncDecisionTests
{
    [TestCase(null, "dirty", BranchSyncAction.Conflict)]
    [TestCase(false, "unknown", BranchSyncAction.Conflict)]
    [TestCase(true, "behind", BranchSyncAction.Update)]
    [TestCase(true, "clean", BranchSyncAction.None)]
    [TestCase(true, "blocked", BranchSyncAction.None)]
    [TestCase(null, null, BranchSyncAction.None)]
    public void Decide_MapsMergeableState(bool? mergeable, string? state, BranchSyncAction expected)
        => BranchSyncDecision.Decide(mergeable, state).Should().Be(expected);

    [TestCase(null, null, false)]
    [TestCase(null, "unknown", false)]
    [TestCase(null, "dirty", true)]
    [TestCase(true, null, true)]
    public void IsKnown(bool? mergeable, string? state, bool expected)
        => BranchSyncDecision.IsKnown(mergeable, state).Should().Be(expected);

    [Test]
    public void AllByTamma_OnlyWhenEveryAuthorIsATammaBot()
    {
        BranchSyncDecision.AllByTamma(new[] { "tamma-agent[bot]", "Tamma[bot]" }).Should().BeTrue();
        BranchSyncDecision.AllByTamma(new[] { "tamma-agent[bot]", "alice" }).Should().BeFalse();
        BranchSyncDecision.AllByTamma(new[] { "tamma" }).Should().BeFalse();
        BranchSyncDecision.AllByTamma(Array.Empty<string>()).Should().BeFalse();
    }

    [TestCase("tamma/42-add-x", true, 42)]
    [TestCase("adl/7-fix", true, 7)]
    [TestCase("feature/42-x", false, 0)]
    [TestCase("tamma/no-number", true, 0)]
    [TestCase(null, false, 0)]
    public void Branches(string? branch, bool isTamma, int issue)
    {
        BranchSyncDecision.IsTammaBranch(branch).Should().Be(isTamma);
        BranchSyncDecision.IssueNumberFromBranch(branch).Should().Be(issue);
    }

    [TestCase("rebase", true)]
    [TestCase(" Rebase ", true)]
    [TestCase("merge", false)]
    [TestCase(null, false)]
    public void WantsRebase(string? value, bool expected)
        => BranchSyncDecision.WantsRebase(value).Should().Be(expected);

    [Test]
    public void Outcomes()
    {
        BranchSyncOutcome.Changed(BranchSyncOutcome.Updated).Should().BeTrue();
        BranchSyncOutcome.Changed(BranchSyncOutcome.Resolved).Should().BeTrue();
        BranchSyncOutcome.Changed(BranchSyncOutcome.UpToDate).Should().BeFalse();
        BranchSyncOutcome.IsSynced(BranchSyncOutcome.UpToDate).Should().BeTrue();
        BranchSyncOutcome.IsSynced(BranchSyncOutcome.NeedsHuman).Should().BeFalse();
        BranchSyncOutcome.IsSynced(null).Should().BeFalse();
    }
}
