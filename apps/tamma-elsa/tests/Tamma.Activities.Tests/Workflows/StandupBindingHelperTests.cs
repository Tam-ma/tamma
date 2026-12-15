using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 41-7 — the standup binding's pure rules: which window a run covers, the document key that
/// makes a re-run of the same window a re-read (AC1), the previous window's key, and the inputs a run
/// cannot start without.
/// </summary>
[TestFixture]
public class StandupBindingHelperTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 9, 30, 0, TimeSpan.Zero);

    [Test]
    public void NoWindowGiven_IsThePreviousWholeUtcDay()
    {
        var w = StandupBindingHelper.ResolveWindow(null, "", Now);

        w.Error.Should().BeEmpty();
        w.Start.Should().Be(new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero));
        w.End.Should().Be(new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero));
    }

    [Test]
    public void AGivenWindow_IsUsed_InUtc()
    {
        var w = StandupBindingHelper.ResolveWindow("2026-12-14T08:00:00+02:00", "2026-12-15T08:00:00+02:00", Now);

        w.Error.Should().BeEmpty();
        w.Start.Should().Be(new DateTimeOffset(2026, 12, 14, 6, 0, 0, TimeSpan.Zero));
        w.End.Offset.Should().Be(TimeSpan.Zero);
    }

    [TestCase("2026-12-14T00:00:00Z", "", "both")]
    [TestCase("", "2026-12-15T00:00:00Z", "both")]
    [TestCase("yesterday", "2026-12-15T00:00:00Z", "windowStartUtc")]
    [TestCase("2026-12-15T00:00:00Z", "2026-12-14T00:00:00Z", "before")]
    [TestCase("2026-12-14T00:00:00Z", "2026-12-14T00:00:00Z", "before")]
    [TestCase("2026-12-01T00:00:00Z", "2026-12-15T00:00:00Z", "7 days")]
    [TestCase("2026-12-15T00:00:00Z", "2026-12-16T00:00:00Z", "future")]
    public void ABadWindow_IsRejected_WithTheReason(string start, string end, string reason)
    {
        var w = StandupBindingHelper.ResolveWindow(start, end, Now);

        w.Error.Should().Contain(reason);
    }

    [Test]
    public void TheDocumentKey_IsTheRepositoryAndTheWindow_SoTheSameWindowIsTheSameDigest()
    {
        var start = new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

        var key = StandupBindingHelper.LifecycleIssueId("acme/shop", start, start.AddDays(1));

        key.Should().Be("acme/shop#standup@2026-12-14T00:00:00.0000000Z..2026-12-15T00:00:00.0000000Z");
        StandupBindingHelper.LifecycleIssueId("https://github.com/Acme/Shop.git", start, start.AddDays(1)).Should().Be(key);
        StandupBindingHelper.LifecycleIssueId("acme/shop", start.AddHours(1), start.AddDays(1)).Should().NotBe(key);
        StandupBindingHelper.LifecycleIssueId("acme/other", start, start.AddDays(1)).Should().NotBe(key);
        StandupBindingHelper.LifecycleIssueId("https://gitea.example/acme/shop", start, start.AddDays(1)).Should().NotBe(key);
    }

    [Test]
    public void TwoWindowsInTheSameMinute_HaveTwoKeys()
    {
        // Review of #757: the key was cut to the minute, so these disjoint windows shared one and the
        // second re-read the first one's digest.
        var at = new DateTimeOffset(2026, 12, 14, 9, 30, 0, TimeSpan.Zero);
        var first = StandupBindingHelper.LifecycleIssueId("acme/shop", at, at.AddSeconds(10));
        var second = StandupBindingHelper.LifecycleIssueId("acme/shop", at.AddSeconds(20), at.AddSeconds(30));
        second.Should().NotBe(first);
        StandupBindingHelper.LifecycleIssueId("acme/shop", at, at.AddTicks(1))
            .Should().NotBe(StandupBindingHelper.LifecycleIssueId("acme/shop", at, at.AddTicks(2)), "every bound is kept in full");
        StandupBindingHelper.LifecycleIssueId("acme/shop", at.ToOffset(TimeSpan.FromHours(3)), at.AddSeconds(10))
            .Should().Be(first, "the same instant written in another offset is the same window");
    }

    [Test]
    public void ThePreviousDigest_IsTheWindowOfTheSameLength_EndingWhereThisOneStarts()
    {
        var start = new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

        StandupBindingHelper.PreviousLifecycleIssueId("acme/shop", start, start.AddDays(1))
            .Should().Be(StandupBindingHelper.LifecycleIssueId("acme/shop", start.AddDays(-1), start));
    }

    [Test]
    public void MissingInput_IsNamed()
    {
        StandupBindingHelper.DescribeMissingInput("").Should().Contain("repository");
        StandupBindingHelper.DescribeMissingInput("acme/shop").Should().BeEmpty();
    }

    [Test]
    public void TheDigestEventData_CarriesTheCountsAndTheWindow()
    {
        var start = new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

        using var doc = JsonDocument.Parse(StandupBindingHelper.BuildWindowDataJson(start, start.AddDays(1), 12, true, findingCount: 3, blockerCount: 1));

        doc.RootElement.GetProperty("eventCount").GetInt32().Should().Be(12);
        doc.RootElement.GetProperty("truncated").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("findingCount").GetInt32().Should().Be(3);
        doc.RootElement.GetProperty("blockerCount").GetInt32().Should().Be(1);
        doc.RootElement.GetProperty("windowStartUtc").GetString().Should().StartWith("2026-12-14T00:00:00");
    }

    [TestCase("""{"findings":[{"title":"a"},{"title":"b"}]}""", 2)]
    [TestCase("{}", 0)]
    [TestCase("nope", 0)]
    [TestCase(null, 0)]
    public void CountFindings_FailsClosedToZero(string? json, int expected)
        => StandupBindingHelper.CountFindings(json).Should().Be(expected);
}
