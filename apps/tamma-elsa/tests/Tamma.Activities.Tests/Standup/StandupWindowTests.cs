using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.Standup;

namespace Tamma.Activities.Tests.Standup;

/// <summary>
/// Story 41-7 — the pure parts of the standup: what the model is shown from the window, the evidence
/// context the citation rule checks against, and the blocker events an accepted digest emits.
/// </summary>
[TestFixture]
public class StandupWindowTests
{
    private static WindowEvent E(long seq, string type, string? issueId = null, string detail = "") => new(
        seq, $"0193c0de-0000-7000-8000-{seq:D12}", type, new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero),
        issueId, detail);

    [Test]
    public void TheModelSeesEachEvent_WithItsIdTypeTimeIssueAndDetail()
    {
        var json = StandupWindow.ProjectForPrompt(new[] { E(1, "CYCLE.STARTED", "acme/shop#7", "started") }, truncated: false);

        using var doc = JsonDocument.Parse(json);
        var e = doc.RootElement.GetProperty("events")[0];
        e.GetProperty("eventId").GetString().Should().Be("0193c0de-0000-7000-8000-000000000001");
        e.GetProperty("type").GetString().Should().Be("CYCLE.STARTED");
        e.GetProperty("issueId").GetString().Should().Be("acme/shop#7");
        e.GetProperty("detail").GetString().Should().Be("started");
        e.GetProperty("at").GetString().Should().StartWith("2026-12-14T10:00:00");
        doc.RootElement.GetProperty("truncated").GetBoolean().Should().BeFalse();
    }

    [Test]
    public void ALongDetail_IsShortened()
    {
        var json = StandupWindow.ProjectForPrompt(new[] { E(1, "CI.FAILED", detail: new string('x', 2000)) }, truncated: true);

        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("events")[0].GetProperty("detail").GetString()!.Length
            .Should().BeLessThanOrEqualTo(StandupWindow.MaxDetailLength + 1);
        doc.RootElement.GetProperty("truncated").GetBoolean().Should().BeTrue(
            "the model is told when the window was cut short, so it does not report the day as complete");
    }

    [Test]
    public void TheEvidenceContext_IsTheWindowsEventIds()
    {
        var ctx = StandupWindow.BuildEvidenceContext(new[] { E(1, "CYCLE.STARTED"), E(2, "PR.CREATED.SUCCESS") });

        using var doc = JsonDocument.Parse(ctx);
        doc.RootElement.GetProperty("evidenceEventIds").EnumerateArray().Select(x => x.GetString())
            .Should().Equal("0193c0de-0000-7000-8000-000000000001", "0193c0de-0000-7000-8000-000000000002");
    }

    [Test]
    public void AnEmptyWindow_GivesNoEvidenceContext()
        => StandupWindow.BuildEvidenceContext(Array.Empty<WindowEvent>()).Should().BeEmpty();

    // ── blockers ─────────────────────────────────────────────────────

    private const string Id1 = "0193c0de-0000-7000-8000-000000000001";
    private const string Id2 = "0193c0de-0000-7000-8000-000000000002";

    private static readonly string Digest = $$$"""
        {"topic":"standup","summary":"s","overallConfidence":0.8,"findings":[
          {"title":"PR #12 merged","summary":"s","relevance":0.5,"confidence":0.9,"citations":["{{{Id1}}}"]},
          {"title":"Issue #7 blocked on CI","summary":"s","relevance":0.9,"confidence":0.8,
           "citations":["{{{Id2}}}","acme/shop#7","not-an-event"],
           "blocker":{"owningRole":"developer","issueId":"acme/shop#7"}},
          {"title":"Deploy waiting","summary":"s","relevance":0.8,"confidence":0.8,"citations":["{{{Id1}}}"],
           "blocker":{"owningRole":"devops"}}
        ]}
        """;

    [Test]
    public void EachFlaggedBlocker_IsOneEvent_WithItsOwnerIssueAndWindowEvidence()
    {
        var blockers = StandupWindow.ReadBlockers(Digest, StandupWindow.BuildEvidenceContext(new[] { E(1, "X"), E(2, "Y") }));

        blockers.Should().HaveCount(2);
        blockers[0].OwningRole.Should().Be("developer");
        blockers[0].IssueId.Should().Be("acme/shop#7");
        blockers[0].Title.Should().Be("Issue #7 blocked on CI");
        blockers[0].EvidenceEventIds.Should().Equal(Id2);
        blockers[1].OwningRole.Should().Be("devops");
        blockers[1].IssueId.Should().BeEmpty();
        blockers[1].EvidenceEventIds.Should().Equal(Id1);
    }

    [Test]
    public void ADigestWithNoFlaggedBlocker_HasNone()
    {
        StandupWindow.ReadBlockers(
            $$$"""{"summary":"s","findings":[{"title":"t","citations":["{{{Id1}}}"]}]}""", "").Should().BeEmpty();
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("not json")]
    [TestCase("[]")]
    public void AnUnreadableDigest_HasNoBlockers(string? json)
        => StandupWindow.ReadBlockers(json, "").Should().BeEmpty();

    [Test]
    public void TheBlockerEvent_CarriesTheWindowTags_AndTheOwnerInItsData()
    {
        var blocker = StandupWindow.ReadBlockers(Digest, StandupWindow.BuildEvidenceContext(new[] { E(2, "Y") }))[0];
        var start = new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

        var evt = StandupWindow.BuildBlockerEvent(blocker, "acme/shop", "41074107-4107-4107-4107-410741074107",
            "acme/shop#standup@2026-12-14T00:00Z", "doc-1", start, start.AddDays(1));

        evt.EventType.Should().Be(StandupEvents.BlockerFlagged);
        evt.Status.Should().Be("success");
        evt.Tags!["repository"].Should().Be("acme/shop");
        evt.Tags["tenantId"].Should().Be("41074107-4107-4107-4107-410741074107");
        evt.Tags["issueId"].Should().Be("acme/shop#7");
        evt.Tags["windowStartUtc"].Should().Be("2026-12-14T00:00:00.0000000+00:00");
        evt.Tags["windowEndUtc"].Should().Be("2026-12-15T00:00:00.0000000+00:00");
        evt.Tags["documentId"].Should().Be("doc-1");
        evt.Data["owningRole"].Should().Be("developer");
        ((IEnumerable<string>)evt.Data["evidenceEventIds"]!).Should().Equal(Id2);
    }
}
