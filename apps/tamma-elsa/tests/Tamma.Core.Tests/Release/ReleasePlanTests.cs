using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Release;

namespace Tamma.Core.Tests.Release;

[TestFixture]
public class ReleasePlanTests
{
    [TestCase("v1.2.3", 1, 2, 3)]
    [TestCase("1.2.3", 1, 2, 3)]
    [TestCase(" v0.10.0 ", 0, 10, 0)]
    public void ParseVersion_ReadsSemver(string tag, int major, int minor, int patch)
        => ReleasePlan.ParseVersion(tag).Should().Be(new ReleasePlan.SemVersion(major, minor, patch));

    [TestCase(null)]
    [TestCase("")]
    [TestCase("deploy-abc1234")]
    [TestCase("v1.2")]
    [TestCase("v1.2.3-rc.1")]
    [TestCase("v01.2.3")]
    public void ParseVersion_RejectsAnythingElse(string? tag)
        => ReleasePlan.ParseVersion(tag).Should().BeNull();

    [Test]
    public void BumpFromCommits_BreakingIsMajor()
    {
        ReleasePlan.BumpFromCommits(new[] { "fix: a", "feat(api)!: drop v1" }).Should().Be(ReleasePlan.Major);
        ReleasePlan.BumpFromCommits(new[] { "feat: a\n\nBREAKING CHANGE: config moved" }).Should().Be(ReleasePlan.Major);
    }

    [Test]
    public void BumpFromCommits_FeatureIsMinor_ElsePatch()
    {
        ReleasePlan.BumpFromCommits(new[] { "fix: a", "feat(ui): b" }).Should().Be(ReleasePlan.Minor);
        ReleasePlan.BumpFromCommits(new[] { "fix: a", "chore: b", "Merge PR #3" }).Should().Be(ReleasePlan.Patch);
        ReleasePlan.BumpFromCommits(Array.Empty<string>()).Should().Be(ReleasePlan.Patch);
    }

    [Test]
    public void Max_TakesTheLargest_AndIgnoresUnknown()
    {
        ReleasePlan.Max("patch", "minor").Should().Be("minor");
        ReleasePlan.Max("major", "patch").Should().Be("major");
        ReleasePlan.Max("patch", "huge", "").Should().Be("patch");
        ReleasePlan.Max().Should().Be("patch");
    }

    [Test]
    public void Next_AppliesTheBump()
    {
        var v = new ReleasePlan.SemVersion(1, 4, 2);
        ReleasePlan.Next(v, "patch").ToString().Should().Be("1.4.3");
        ReleasePlan.Next(v, "minor").ToString().Should().Be("1.5.0");
        ReleasePlan.Next(v, "major").ToString().Should().Be("2.0.0");
    }

    [Test]
    public void Next_FirstRelease_Starts_At_0_1_0_Or_1_0_0()
    {
        ReleasePlan.Next(null, "patch").ToString().Should().Be("0.1.0");
        ReleasePlan.Next(null, "minor").ToString().Should().Be("0.1.0");
        ReleasePlan.Next(null, "major").ToString().Should().Be("1.0.0");
    }

    [Test]
    public void BranchName_UsesTheTammaPrefix()
        => ReleasePlan.BranchName(new ReleasePlan.SemVersion(1, 2, 0)).Should().Be("tamma/release-v1.2.0");

    [Test]
    public void ParsePlan_ReadsTheLastJsonObject_AndCanOnlyRaiseTheBump()
    {
        const string reply = "Here is the plan:\n```json\n{\"bump\": \"patch\", \"blockers\": [], \"summary\": \"fixes\"}\n```";
        var plan = ReleasePlan.ParsePlan(reply, ReleasePlan.Minor);
        plan.Should().NotBeNull();
        plan!.Bump.Should().Be(ReleasePlan.Minor, "the plan may not lower the rule's bump");
        plan.Blockers.Should().BeEmpty();
        plan.Summary.Should().Be("fixes");

        ReleasePlan.ParsePlan("{\"bump\":\"major\",\"blockers\":[\"#4 says unfinished\", \"\"]}", ReleasePlan.Patch)!
            .Should().BeEquivalentTo(new ReleasePlan.PlanReply(ReleasePlan.Major, new[] { "#4 says unfinished" }, ""));
    }

    [TestCase(null)]
    [TestCase("no json here")]
    [TestCase("{\"blockers\": []}")]
    [TestCase("{\"bump\": \"huge\"}")]
    [TestCase("{\"bump\": ")]
    [TestCase("{\"bump\":\"patch\",\"blockers\":\"Migration is unfinished\"}")]
    [TestCase("{\"bump\":\"patch\",\"blockers\":[{\"issue\":4}]}")]
    public void ParsePlan_Unreadable_IsNull(string? reply)
        => ReleasePlan.ParsePlan(reply, ReleasePlan.Patch).Should().BeNull();

    [Test]
    public void ParsePlan_IgnoresBracesInsideStrings()
        => ReleasePlan.ParsePlan("{\"bump\":\"minor\",\"summary\":\"adds {x} support\"}", ReleasePlan.Patch)!
            .Summary.Should().Be("adds {x} support");

    [Test]
    public void Events_HaveTheCanonicalShape_AndOneRunPerRepo()
    {
        ReleaseEvents.IsFailureEvent(ReleaseEvents.Failed).Should().BeTrue();
        ReleaseEvents.IsFailureEvent(ReleaseEvents.TaggedSuccess).Should().BeFalse();
        ReleaseEvents.CorrelationId("t1", "acme/w").Should().Be("release-t1-acme/w");
        ReleaseEvents.CorrelationId(null, "acme/w").Should().Be("release-none-acme/w");
    }
}
