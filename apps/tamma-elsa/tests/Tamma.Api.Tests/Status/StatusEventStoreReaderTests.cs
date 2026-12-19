using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Api.Services.Status;
using Tamma.Core.Status;

namespace Tamma.Api.Tests.Status;

/// <summary>The event-store gather: how recorded DCB events map onto live sources.</summary>
[TestFixture]
public sealed class StatusEventStoreReaderTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-1111-0000-0000-000000000000");

    private static StatusSourceContext Ctx(params string[] tokens) =>
        new(Tenant, Guid.NewGuid(), "run-1", Guid.NewGuid(), tokens, new StatusLinkBuilder("https://tamma.example", Tenant));

    private static EventStoreStatusReader Reader(InMemoryTenantEventRepository events) =>
        new(events, NullLogger<EventStoreStatusReader>.Instance);

    [Test]
    public async Task A_work_item_status_change_is_a_tracker_source_with_its_new_state_and_an_event_link()
    {
        var events = new InMemoryTenantEventRepository();
        var evt = events.Add(Tenant, "WORKITEM.STATUS_CHANGED.SUCCESS",
            tags: new { issueId = "D15-26" },
            data: new { workItemId = "D15-26", key = "D15-26", title = "Status answer", from = "todo", to = "in_progress" });

        var s = (await Reader(events).ReadAsync(Ctx(), CancellationToken.None)).Sources.Single();

        s.Kind.Should().Be(LiveSourceKind.TrackerIssues);
        s.State.Should().Be("in_progress");
        s.Title.Should().Be("Status answer");
        s.EntityKey.Should().Be("workitem:D15-26");
        s.SourceId.Should().Be($"event:{evt.SequenceNumber}");
        s.Link.Should().StartWith($"https://tamma.example/api/v1/orgs/{Tenant}/audit?action=WORKITEM.STATUS_CHANGED.SUCCESS");
        s.Tier.Should().Be(SourceTier.Live);
    }

    [Test]
    public async Task A_workflow_family_event_with_a_correlation_id_is_a_run_and_the_newest_event_wins()
    {
        var events = new InMemoryTenantEventRepository();
        var corr = Guid.NewGuid().ToString("D");
        events.Add(Tenant, "CYCLE.STARTED", tags: new { correlationId = corr }, data: new { title = "Cycle D1" });
        events.Add(Tenant, "CYCLE.FAILED", tags: new { correlationId = corr }, data: new { title = "Cycle D1", reason = "tests red" });

        var sources = (await Reader(events).ReadAsync(Ctx(), CancellationToken.None)).Sources;
        sources.Should().OnlyContain(s => s.Kind == LiveSourceKind.WorkflowRuns && s.EntityKey == $"run:{corr}");

        var rec = StatusReconciler.Reconcile(sources, new[] { "workflow runs" });
        var claim = rec.Claims.Single();
        claim.State.Should().Be("failed");
        claim.Bucket.Should().Be(ClaimBucket.Waiting);
        claim.SourceLink.Should().Be($"https://tamma.example/api/v1/runs/{corr}");
    }

    [Test]
    public async Task A_bare_success_event_is_filed_as_recorded_not_as_completed_work()
    {
        var events = new InMemoryTenantEventRepository();
        events.Add(Tenant, "WORKITEM.UPDATED.SUCCESS", tags: new { issueId = "D9" }, data: new { workItemId = "D9", title = "Renamed" });

        var s = (await Reader(events).ReadAsync(Ctx(), CancellationToken.None)).Sources.Single();
        s.State.Should().Be("recorded");
        StatusReconciler.StateToBucket(s.State).Should().Be(ClaimBucket.Other);
    }

    [Test]
    public async Task CI_and_merge_events_are_pull_request_sources()
    {
        var events = new InMemoryTenantEventRepository();
        events.Add(Tenant, "CI.BUILD_STATUS_READ.FAILED", tags: new { issueId = "acme/web#4" }, data: new { prNumber = 4, reason = "red" });

        var s = (await Reader(events).ReadAsync(Ctx(), CancellationToken.None)).Sources.Single();
        s.Kind.Should().Be(LiveSourceKind.PullRequests);
        s.State.Should().Be("failed");
    }

    [Test]
    public async Task Records_that_do_not_match_the_subject_are_left_out_and_events_with_no_entity_are_skipped()
    {
        var events = new InMemoryTenantEventRepository();
        events.Add(Tenant, "WORKITEM.STATUS_CHANGED.SUCCESS", tags: new { issueId = "D15-1" }, data: new { workItemId = "D15-1", title = "In scope", to = "done" });
        events.Add(Tenant, "WORKITEM.STATUS_CHANGED.SUCCESS", tags: new { issueId = "D99-1" }, data: new { workItemId = "D99-1", title = "Other", to = "done" });
        events.Add(Tenant, "SOME.UNRELATED.SUCCESS");

        var read = await Reader(events).ReadAsync(Ctx("d15-1"), CancellationToken.None);
        read.Sources.Should().ContainSingle().Which.Title.Should().Be("In scope");
    }

    [Test]
    public async Task A_full_window_says_it_searched_the_newest_rows_only()
    {
        var events = new InMemoryTenantEventRepository();
        for (var i = 0; i < EventStoreStatusReader.EventRows + 5; i++)
            events.Add(Tenant, "WORKITEM.STATUS_CHANGED.SUCCESS", tags: new { issueId = $"W{i}" }, data: new { workItemId = $"W{i}", title = $"t{i}", to = "done" });

        var read = await Reader(events).ReadAsync(Ctx(), CancellationToken.None);
        read.TruncationNote.Should().Be($"Searched the newest {EventStoreStatusReader.EventRows} events only.");
    }
}
