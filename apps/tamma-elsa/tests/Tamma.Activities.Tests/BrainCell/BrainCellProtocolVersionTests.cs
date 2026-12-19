using FluentAssertions;
using NUnit.Framework;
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

    [TestCase(null, true)]
    [TestCase("v1", true)]
    [TestCase("v3", true)]
    [TestCase("v9", false)]
    public void IsSupported(string? raw, bool supported)
        => BrainCellProtocolVersion.IsSupported(raw).Should().Be(supported);

    [Test]
    public void Every_desktop_policy_keeps_v3_as_v3()
    {
        DesktopTriagePolicy.Initial("""{"title":"x","labels":[]}""", "v3").ProtocolVersion.Should().Be("v3");
        DesktopTriagePolicy.Initial("""{"title":"x","labels":[]}""", "v3").IsAtLeastV2.Should().BeTrue();
    }
}
