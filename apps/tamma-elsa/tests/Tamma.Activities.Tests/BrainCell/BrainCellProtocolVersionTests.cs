using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>D14-1: "v3" is never silently downgraded to "v1" and keeps every v2+ capability.</summary>
[TestFixture]
public class BrainCellProtocolVersionTests
{
    [TestCase(null, "v1")]
    [TestCase("", "v1")]
    [TestCase("  ", "v1")]
    [TestCase("v1", "v1")]
    [TestCase("v2", "v2")]
    [TestCase("V2", "v2")]
    [TestCase("v3", "v3")]
    [TestCase(" V3 ", "v3")]
    [TestCase("v4", "v1")]
    public void Normalize(string? raw, string expected)
        => BrainCellProtocolVersion.Normalize(raw).Should().Be(expected);

    [TestCase(null, false, false)]
    [TestCase("v1", false, false)]
    [TestCase("v2", true, false)]
    [TestCase("v3", true, true)]
    [TestCase("V3", true, true)]
    public void AtLeast(string? raw, bool v2, bool v3)
    {
        BrainCellProtocolVersion.IsAtLeastV2(raw).Should().Be(v2);
        BrainCellProtocolVersion.IsAtLeastV3(raw).Should().Be(v3);
    }

    [Test]
    public void Every_desktop_policy_keeps_v3_as_v3()
    {
        DesktopTriagePolicy.Initial("""{"title":"x","labels":[]}""", "v3").ProtocolVersion.Should().Be("v3");
        DesktopTriagePolicy.Initial("""{"title":"x","labels":[]}""", "v3").IsAtLeastV2.Should().BeTrue();
    }

    private const string ChoreIssue = "{\"title\":\"t\",\"labels\":[\"tamma:chore\"]}";

    [TestCase("v1", "v1", "run_expired")]
    [TestCase("v2", "v2", "wait_expired")]
    [TestCase("v3", "v3", "wait_expired")]
    [TestCase("v9", "v1", "run_expired")]
    public void Cycle_policy_keeps_the_version_and_treats_v3_as_v2_or_higher(string asked, string kept, string expiry)
    {
        var s = DesktopCyclePolicy.Initial(ChoreIssue, isChild: false, protocolVersion: asked);
        s.ProtocolVersion.Should().Be(kept);
        s.IsAtLeastV2.Should().Be(kept != "v1");
        s.IsV3.Should().Be(kept == "v3");
        DesktopCyclePolicy.Advance(s, WaitForDesktopStepActivity.OutcomeExpired, null).ReasonCode.Should().Be(expiry);
    }

    [TestCase("v1", "v1", "run_expired")]
    [TestCase("v2", "v2", "wait_expired")]
    [TestCase("v3", "v3", "wait_expired")]
    [TestCase("v9", "v1", "run_expired")]
    public void Coding_policy_keeps_the_version_and_treats_v3_as_v2_or_higher(string asked, string kept, string expiry)
    {
        var s = DesktopCodingPolicy.Initial(ChoreIssue, isChild: false, protocolVersion: asked);
        s.ProtocolVersion.Should().Be(kept);
        s.IsAtLeastV2.Should().Be(kept != "v1");
        s.IsV3.Should().Be(kept == "v3");
        DesktopCodingPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeExpired, null).ReasonCode.Should().Be(expiry);
    }

    [TestCase("v1", false, "v1")]
    [TestCase("v2", false, "v2")]
    [TestCase("v2", true, "v2")]
    [TestCase("v3", false, "v2")]
    [TestCase("v3", true, "v3")]
    public void The_bridge_keeps_v3_only_when_full_v3_is_active(string requested, bool active, string effective)
        => ElsaBrainCellBridgeService.EffectiveProtocolVersion(requested, active).Should().Be(effective);
}
