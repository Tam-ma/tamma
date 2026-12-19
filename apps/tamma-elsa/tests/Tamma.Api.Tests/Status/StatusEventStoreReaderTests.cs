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
        new(Tenant, Guid.NewGuid(), "run-1", Guid.NewGuid(), tokens, new StatusLinkBuilder("https://dash.example"));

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
        s.Link.Should().Be($"https://dash.example/events/{evt.SequenceNumber}");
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

        var rec = StatusReconciler.Reconcile(sources, new[] { "workflow run events" });
        var claim = rec.Claims.Single();
        claim.State.Should().Be("failed");
        claim.Bucket.Should().Be(ClaimBucket.Waiting);
        claim.SourceLink.Should().Be($"https://dash.example/events/{sources.Max(x => x.Seq)}", "the claim links to the newest event it rests on");
    }

    [Test]
    public async Task A_bare_success_on_one_operation_is_filed_as_succeeded_under_Other_not_as_completed_work()
    {
        var events = new InMemoryTenantEventRepository();
        events.Add(Tenant, "WORKITEM.UPDATED.SUCCESS", tags: new { issueId = "D9" }, data: new { workItemId = "D9", title = "Renamed" });

        var s = (await Reader(events).ReadAsync(Ctx(), CancellationToken.None)).Sources.Single();
        s.State.Should().Be("succeeded");
        StatusReconciler.StateToBucket(s.State).Should().Be(ClaimBucket.Other);
    }

    // Real SaaS event names (the *Events.cs / *EventTypes.cs catalogue and the emitters).
    [TestCase("WORKFLOW.RETRY_EXCEEDED", "failed")]
    [TestCase("AGENT.CREDENTIAL.DENIED", "failed")]
    [TestCase("ACTION.GATE.DENIED", "failed")]
    [TestCase("REPO.ACCESS_CHECK.DENIED", "failed")]
    [TestCase("BILLING.QUOTA.EXCEEDED", "failed")]
    [TestCase("AGENT.TOOL.REFUSED", "failed")]
    [TestCase("AUTH.CREDENTIAL.REFUSED", "failed")]
    [TestCase("AGENT.RUN.FAILED", "failed")]
    [TestCase("CYCLE.STEP_FAILED", "failed")]
    [TestCase("AGENT.TRAIL.WRITE_FAILED", "failed")]
    [TestCase("ACCEPTANCE.DECIDED.NEEDS_HUMAN", "waiting")]
    [TestCase("AGENT.FAILOVER.HELD", "waiting")]
    [TestCase("AGENT.RUN.SUCCESS", "completed")]
    [TestCase("AGENT.TASK.SUCCESS", "completed")]
    [TestCase("AGENT.DISPATCH.SUCCESS", "completed")]
    [TestCase("CYCLE.COMPLETED", "completed")]
    [TestCase("AUTH.LOGIN.SUCCESS", "succeeded")]
    [TestCase("AGENT.TOOL_CALL.SUCCESS", "succeeded")]
    [TestCase("BILLING.PAYMENT.SUCCEEDED", "succeeded")]
    [TestCase("AGENT.RUN.STARTED", "running")]
    [TestCase("AGENT_DISPATCH.RUN_TRIGGERED.SUCCESS", "succeeded")]
    [TestCase("CYCLE.STARTED", "running")]
    [TestCase("CYCLE.OUTCOME.RECORDED", "recorded")]
    public void The_state_of_an_event_comes_from_the_last_segment_of_its_real_type(string type, string expected)
    {
        EventStoreStatusReader.EventState(type).Should().Be(expected);
    }

    [Test]
    public void Stop_reasons_land_where_why_did_the_run_stop_and_what_failed_look()
    {
        foreach (var type in new[] { "WORKFLOW.RETRY_EXCEEDED", "AGENT.CREDENTIAL.DENIED", "BILLING.QUOTA.EXCEEDED" })
        {
            var state = EventStoreStatusReader.EventState(type);
            StatusReconciler.StateToBucket(state).Should().Be(ClaimBucket.Waiting, type);
        }
    }

    [Test]
    public async Task A_run_whose_start_names_the_subject_but_whose_completion_does_not_is_reported_by_its_newest_event()
    {
        var events = new InMemoryTenantEventRepository();
        var corr = Guid.NewGuid().ToString("D");
        // The start event names D15 and a work item; the completion event has only the run's correlation id.
        events.Add(Tenant, "AGENT.RUN.STARTED", tags: new { correlationId = corr }, data: new { workItemId = "D15-26", title = "D15-26 status answer" });
        var done = events.Add(Tenant, "AGENT.RUN.SUCCESS", tags: new { correlationId = corr }, data: new { });
        events.Add(Tenant, "AGENT.RUN.STARTED", tags: new { correlationId = "unrelated" }, data: new { title = "Another run" });

        var read = await Reader(events).ReadAsync(Ctx("d15"), CancellationToken.None);
        read.Sources.Should().HaveCount(2, "both events of the matching run are kept; the unrelated run is not");
        read.Sources.Should().OnlyContain(s => s.EntityKey == $"run:{corr}");

        var claim = StatusReconciler.Reconcile(read.Sources, new[] { "workflow run events" }).Claims.Single();
        claim.State.Should().Be("completed", "the completion event is the newest for the run, whichever event named the subject");
        claim.Statement.Should().StartWith("D15-26 status answer", "the completion event borrows the run's title");
        claim.SourceLink.Should().Be($"https://dash.example/events/{done.SequenceNumber}");
    }

    [Test]
    public async Task Chat_status_task_approval_and_channel_events_are_excluded_by_the_query_not_after_reading()
    {
        var events = new InMemoryTenantEventRepository();
        events.Add(Tenant, "WORKITEM.STATUS_CHANGED.SUCCESS", tags: new { issueId = "D1" }, data: new { workItemId = "D1", title = "Real", to = "done" });
        for (var i = 0; i < EventStoreStatusReader.EventRows + 50; i++)
            events.Add(Tenant, i % 2 == 0 ? "CHAT.MESSAGE.RECEIVED" : "CHAT.MESSAGE.SENT", tags: new { correlationId = Guid.NewGuid().ToString() });
        events.Add(Tenant, "STATUS.ANSWER.COMPLETED", tags: new { correlationId = "c" });
        events.Add(Tenant, "TASK.ASSIGNED.SUCCESS", tags: new { correlationId = "c" });
        events.Add(Tenant, "APPROVAL.REQUESTED.SUCCESS", tags: new { correlationId = "c" });
        events.Add(Tenant, "CHANNEL.MESSAGE.RECEIVED", tags: new { correlationId = "c" });

        var read = await Reader(events).ReadAsync(Ctx(), CancellationToken.None);

        read.Sources.Should().ContainSingle().Which.Title.Should().Be("Real");
        read.TruncationNote.Should().BeNull("the chat traffic never counted against the 500-row window");
        events.LastExcludedPrefixes.Should().BeEquivalentTo("CHAT.", "STATUS.", "TASK.", "APPROVAL.", "CHANNEL.");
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
