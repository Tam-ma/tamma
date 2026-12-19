using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Status;

namespace Tamma.Core.Tests.Status;

/// <summary>
/// D15-26 steps 3 and 4 (computed part) — reconcile precedence (live beats docs; newest event
/// wins) and the computed claim-source check.
/// </summary>
[TestFixture]
public sealed class StatusReconcilerTests
{
    private static DateTimeOffset T(string iso) => DateTimeOffset.Parse(iso, System.Globalization.CultureInfo.InvariantCulture);

    private static GatheredSource Live(string id, string key, LiveSourceKind kind, string state, string at) => new()
    {
        SourceId = id,
        ReadInRunId = "wf",
        EntityKey = key,
        Kind = kind,
        Tier = SourceTier.Live,
        Seq = 1,
        RecordedAt = T(at),
        State = state,
        Title = $"title {id}",
        Summary = string.Empty,
        Link = $"https://tamma.example/runs/{id}",
    };

    [Test]
    public void Live_decision_beats_stale_pr_body_and_newest_event_wins()
    {
        var sources = new List<GatheredSource>
        {
            new()
            {
                SourceId = "pr-body:855", ReadInRunId = "wf-1", EntityKey = "decision:model-routing",
                Kind = LiveSourceKind.PullRequests, Tier = SourceTier.DocOrPrBody, Seq = 10,
                RecordedAt = T("2026-12-18T10:00:00Z"), State = "awaiting_owner_approval",
                Title = "PR #855 body", Summary = "Awaiting owner approval", WaitingOn = "owner",
                Link = "https://github.com/Tam-ma/tamma-desktop/pull/855",
            },
            new()
            {
                SourceId = "task:1", ReadInRunId = "wf-1", EntityKey = "decision:model-routing",
                Kind = LiveSourceKind.DecisionBoard, Tier = SourceTier.Live, Seq = 2,
                RecordedAt = T("2026-12-18T11:00:00Z"), State = "decided",
                Title = "tamma/model-routing", Summary = "Owner selected confirm-first",
                Link = "https://tamma.example/api/tasks/1",
            },
            new()
            {
                SourceId = "event:100", ReadInRunId = "wf-1", EntityKey = "run:wf-99",
                Kind = LiveSourceKind.EventStore, Tier = SourceTier.Live, Seq = 100,
                RecordedAt = T("2026-12-18T09:00:00Z"), State = "running",
                Title = "Run wf-99", Summary = "started", Link = "https://tamma.example/e/100",
            },
            new()
            {
                SourceId = "event:105", ReadInRunId = "wf-1", EntityKey = "run:wf-99",
                Kind = LiveSourceKind.EventStore, Tier = SourceTier.Live, Seq = 105,
                RecordedAt = T("2026-12-18T09:05:00Z"), State = "completed",
                Title = "Run wf-99", Summary = "all checks green", Link = "https://tamma.example/e/105",
            },
        };

        var rec = StatusReconciler.Reconcile(sources, new[] { "decision board", "PRs & checks" });

        var dec = rec.Claims.Single(c => c.EntityKey == "decision:model-routing");
        dec.Bucket.Should().Be(ClaimBucket.Done);
        dec.SourceId.Should().Be("task:1");
        rec.StaleItems.Should().ContainSingle();
        rec.StaleItems[0].StaleSourceId.Should().Be("pr-body:855");
        rec.StaleItems[0].LiveState.Should().Be("decided");

        var run = rec.Claims.Single(c => c.EntityKey == "run:wf-99");
        run.Bucket.Should().Be(ClaimBucket.Done);
        run.SourceId.Should().Be("event:105");
    }

    [Test]
    public void A_doc_that_agrees_with_the_live_source_is_not_stale()
    {
        var doc = Live("doc", "decision:x", LiveSourceKind.PullRequests, "approved", "2026-12-18T10:00:00Z") with { Tier = SourceTier.DocOrPrBody };
        var live = Live("live", "decision:x", LiveSourceKind.DecisionBoard, "decided", "2026-12-18T11:00:00Z");
        StatusReconciler.Reconcile(new[] { doc, live }, new[] { "x" }).StaleItems.Should().BeEmpty();
    }

    [Test]
    public void A_doc_never_wins_even_when_newer_than_the_live_source()
    {
        var doc = Live("doc", "decision:x", LiveSourceKind.PullRequests, "pending", "2026-12-19T10:00:00Z") with { Tier = SourceTier.DocOrPrBody };
        var live = Live("live", "decision:x", LiveSourceKind.DecisionBoard, "decided", "2026-12-18T11:00:00Z");
        var rec = StatusReconciler.Reconcile(new[] { doc, live }, new[] { "x" });
        rec.Claims.Single().SourceId.Should().Be("live");
        rec.StaleItems.Should().ContainSingle(s => s.StaleSourceId == "doc");
    }

    [Test]
    public void A_newer_event_moves_the_run_state_but_keeps_its_title_and_wait()
    {
        var row = Live("run:wf-9", "run:wf-9", LiveSourceKind.WorkflowRuns, "waiting", "2026-12-18T09:00:00.500Z") with
        {
            Title = "D15-1 (adl.feature)",
            WaitingOn = "You",
        };
        var ev = Live("event:7", "run:wf-9", LiveSourceKind.EventStore, "failed", "2026-12-18T09:00:01Z") with { Seq = 7, Title = "wf-9" };

        var rec = StatusReconciler.Reconcile(new[] { row, ev }, new[] { "workflow runs" });
        var claim = rec.Claims[0];
        claim.SourceId.Should().Be("event:7");
        claim.State.Should().Be("failed");
        claim.Statement.Should().StartWith("D15-1 (adl.feature) — failed");
        claim.WaitingOn.Should().Be("You");

        // An older event loses to the row.
        var old = Live("event:8", "run:wf-9", LiveSourceKind.EventStore, "running", "2026-12-18T09:00:00Z") with { Seq = 8 };
        StatusReconciler.Reconcile(new[] { row, old }, new[] { "workflow runs" }).Claims[0].SourceId.Should().Be("run:wf-9");
    }

    [Test]
    public void At_the_same_time_the_run_row_beats_its_event()
    {
        var row = Live("run:wf-9", "run:wf-9", LiveSourceKind.WorkflowRuns, "waiting", "2026-12-18T09:00:00Z");
        var ev = Live("event:99", "run:wf-9", LiveSourceKind.EventStore, "running", "2026-12-18T09:00:00.000Z") with { Seq = 99 };
        StatusReconciler.Reconcile(new[] { ev, row }, new[] { "workflow runs" }).Claims[0].SourceId.Should().Be("run:wf-9");
    }

    [Test]
    public void Cancelled_work_is_left_out_and_unknown_states_are_other()
    {
        var sources = new[]
        {
            Live("a", "run:a", LiveSourceKind.WorkflowRuns, "completed", "2026-12-18T00:00:00Z"),
            Live("b", "run:b", LiveSourceKind.WorkflowRuns, "waiting", "2026-12-18T00:00:00Z"),
            Live("c", "run:c", LiveSourceKind.WorkflowRuns, "cancelled", "2026-12-18T00:00:00Z"),
            Live("d", "run:d", LiveSourceKind.WorkflowRuns, "recorded", "2026-12-18T00:00:00Z"),
        };
        var r = StatusReconciler.Reconcile(sources, new[] { "workflow runs" });
        r.Claims.Should().NotContain(c => c.EntityKey == "run:c");
        r.Claims.Single(c => c.EntityKey == "run:d").Bucket.Should().Be(ClaimBucket.Other);
        r.Claims.Single(c => c.EntityKey == "run:b").WaitingOn.Should().Be("not recorded");
    }

    [Test]
    public void Computed_check_rejects_unsourced_and_cross_run_claims()
    {
        var gathered = new List<GatheredSource>
        {
            Live("s-live", "e1", LiveSourceKind.EventStore, "completed", "2026-12-18T12:00:00Z") with { ReadInRunId = "wf-current" },
            Live("s-old-run", "e2", LiveSourceKind.EventStore, "completed", "2026-12-18T11:00:00Z") with { ReadInRunId = "wf-previous" },
        };

        var ok = StatusReconciler.VerifyClaims("wf-current", new[]
        {
            new StatusClaim { Bucket = ClaimBucket.Done, EntityKey = "e1", Statement = "E1 done", SourceId = "s-live", SourceLink = "https://tamma.example/e/1", State = "completed" },
        }, gathered);
        ok.Ok.Should().BeTrue();

        var bad = StatusReconciler.VerifyClaims("wf-current", new[]
        {
            new StatusClaim { Bucket = ClaimBucket.Done, EntityKey = "e2", Statement = "E2 from old run", SourceId = "s-old-run", SourceLink = "https://tamma.example/e/0", State = "completed" },
            new StatusClaim { Bucket = ClaimBucket.Waiting, EntityKey = "e3", Statement = "Guessed claim", WaitingOn = "You", SourceId = "hallucinated", SourceLink = "https://example.invalid", State = "waiting" },
            new StatusClaim { Bucket = ClaimBucket.Done, EntityKey = "e4", Statement = "No link", SourceId = "s-live", SourceLink = "  ", State = "completed" },
        }, gathered);
        bad.Ok.Should().BeFalse();
        bad.UnsourcedClaimIds.Should().HaveCount(3);
    }
}
