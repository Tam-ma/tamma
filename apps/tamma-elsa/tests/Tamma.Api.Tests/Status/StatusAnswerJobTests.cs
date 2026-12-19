using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Tamma.Api.Services.Status;
using Tamma.Core.Status;

namespace Tamma.Api.Tests.Status;

/// <summary>
/// D15-26 Part A — the <c>status-answer</c> job, SaaS port: classify → gather (read-only) →
/// reconcile → answer (computed check) → fix-stale; emits <c>STATUS.ANSWER.COMPLETED</c> and
/// <c>STATUS.STALE.FLAGGED</c>; never asks the person.
/// </summary>
[TestFixture]
public sealed class StatusAnswerJobTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid User = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid Conversation = Guid.Parse("cccccccc-0000-0000-0000-000000000001");

    private static StatusAnswerJob NewJob(
        InMemoryTenantEventRepository events,
        IEnumerable<IStatusSourceReader> readers,
        Microsoft.Extensions.Logging.ILogger<StatusAnswerJob>? logger = null) =>
        new(readers, events,
            Options.Create(new StatusAnswerOptions { DashboardBaseUrl = "https://dash.example" }),
            logger ?? NullLogger<StatusAnswerJob>.Instance);

    private static FakeStatusReader DecisionReader(params GatheredSource[] sources) =>
        new("fake-board", new[] { LiveSourceKind.DecisionBoard, LiveSourceKind.Approvals }, _ => sources);

    private static FakeStatusReader RunReader(params GatheredSource[] sources) =>
        new("fake-runs", new[] { LiveSourceKind.WorkflowRuns, LiveSourceKind.EventStore }, _ => sources);

    [Test]
    public async Task Runs_the_five_stages_in_order_and_sources_every_claim_with_a_full_link()
    {
        var events = new InMemoryTenantEventRepository();
        var board = DecisionReader(
            FakeStatusReader.Source("task:1", "task:1", LiveSourceKind.DecisionBoard, "pending", "Approve plan for D15",
                waitingOn: "member role", link: "https://dash.example/tasks?session=1"));
        var runs = RunReader(
            FakeStatusReader.Source("run:r1", "run:r1", LiveSourceKind.WorkflowRuns, "completed", "D15-1 (single-issue-cycle)"));
        var job = NewJob(events, new IStatusSourceReader[] { board, runs });

        var res = await job.RunAsync(Tenant, User, Conversation, "What's the status of the project?", CancellationToken.None);

        res.StageTrace.Should().Equal("classify", "gather", "reconcile", "answer", "fix-stale");
        res.ComputedCheckOk.Should().BeTrue();
        res.Reply.Should().Contain("Approve plan for D15").And.Contain("\\[waiting on: member role\\]");
        foreach (var line in res.Reply.Split('\n').Where(l => l.StartsWith("- ")))
            line.Should().MatchRegex(@"\(\[source\]\(https://\S+\)\)");
        board.Contexts.Single().TenantId.Should().Be(Tenant);
        board.Contexts.Single().UserId.Should().Be(User);
    }

    [Test]
    public async Task Gather_is_read_only_so_only_status_events_are_ever_appended()
    {
        var events = new InMemoryTenantEventRepository();
        var job = NewJob(events, new IStatusSourceReader[]
        {
            DecisionReader(FakeStatusReader.Source("task:1", "task:1", LiveSourceKind.DecisionBoard, "pending", "Pick db", waitingOn: "x")),
        });

        await job.RunAsync(Tenant, User, Conversation, "What's waiting on me?", CancellationToken.None);

        events.Appended.Should().NotBeEmpty();
        events.Appended.Should().OnlyContain(e => e.Type.StartsWith("STATUS.", StringComparison.Ordinal));
        events.Appended.Should().NotContain(e => e.Type.StartsWith("TASK.", StringComparison.Ordinal)
            || e.Type.StartsWith("APPROVAL.", StringComparison.Ordinal),
            "the job never asks the person: it creates no task or approval");
    }

    [Test]
    public async Task Emits_ANSWER_COMPLETED_scoped_to_the_tenant_with_user_id_tags_and_no_question_text()
    {
        var events = new InMemoryTenantEventRepository();
        var job = NewJob(events, new IStatusSourceReader[]
        {
            RunReader(FakeStatusReader.Source("run:r1", "run:r1", LiveSourceKind.WorkflowRuns, "running", "D15-1")),
        });

        var res = await job.RunAsync(Tenant, User, Conversation,
            "Is D15 done? my email is jane.doe@example.com token=sk-ant-abcdefghijklmnop", CancellationToken.None);

        var evt = events.Appended.Single(e => e.Type == StatusEvents.AnswerCompleted);
        evt.Type.Should().Be("STATUS.ANSWER.COMPLETED");
        evt.TenantId.Should().Be(Tenant);
        var tags = JsonDocument.Parse(evt.Tags).RootElement;
        tags.GetProperty("userId").GetString().Should().Be(User.ToString("D"));
        tags.GetProperty("tenantId").GetString().Should().Be(Tenant.ToString("D"));
        tags.GetProperty("workflowId").GetString().Should().Be(res.RunId);
        tags.GetProperty("correlationId").GetString().Should().Be(Conversation.ToString("D"));
        var data = JsonDocument.Parse(evt.Data).RootElement;
        data.GetProperty("claims").GetInt32().Should().Be(res.Claims);
        data.GetProperty("computedCheckOk").GetBoolean().Should().BeTrue();

        foreach (var e in events.Appended)
        {
            var raw = e.Tags + e.Data + e.Metadata;
            raw.Should().NotContain("jane.doe@example.com").And.NotContain("sk-ant-").And.NotContain("Is D15 done");
        }
    }

    [Test]
    public async Task Live_source_beats_a_stale_doc_flags_it_and_emits_STALE_FLAGGED_once_per_item()
    {
        var events = new InMemoryTenantEventRepository();
        var doc = FakeStatusReader.Source("pr-body:855", "decision:model-routing", LiveSourceKind.PullRequests, "awaiting_owner_approval",
            "PR #855 body", tier: SourceTier.DocOrPrBody, summary: "Awaiting owner approval token=hunter2hunter2",
            at: DateTimeOffset.Parse("2026-12-18T10:00:00Z"), link: "https://github.com/Tam-ma/tamma/pull/855");
        var live = FakeStatusReader.Source("task:9", "decision:model-routing", LiveSourceKind.DecisionBoard, "decided",
            "model-routing", at: DateTimeOffset.Parse("2026-12-18T11:00:00Z"), link: "https://dash.example/tasks?session=9");
        var job = NewJob(events, new IStatusSourceReader[]
        {
            new FakeStatusReader("docs", new[] { LiveSourceKind.DecisionBoard }, _ => new[] { doc }),
            DecisionReader(live),
        });

        var res = await job.RunAsync(Tenant, User, Conversation, "Did we decide model-routing?", CancellationToken.None);

        res.StaleFlagged.Should().Be(1);
        res.Reply.Should().Contain("Stale docs / PR bodies flagged").And.Contain("[stale source](https://github.com/Tam-ma/tamma/pull/855)");
        res.Reply.Should().Contain("model-routing — decided");
        var stale = events.Appended.Where(e => e.Type == StatusEvents.StaleFlagged).ToList();
        stale.Should().ContainSingle();
        stale[0].Type.Should().Be("STATUS.STALE.FLAGGED");
        stale[0].TenantId.Should().Be(Tenant);
        var data = JsonDocument.Parse(stale[0].Data).RootElement;
        data.GetProperty("staleSourceId").GetString().Should().Be("pr-body:855");
        data.GetProperty("liveSourceId").GetString().Should().Be("task:9");
        data.GetProperty("liveState").GetString().Should().Be("decided");
        stale[0].Data.Should().NotContain("hunter2hunter2", "stale text is redacted before it is stored");
    }

    [Test]
    public async Task A_record_with_no_link_cannot_become_a_claim_so_it_is_dropped_and_said_never_shown_bare()
    {
        var events = new InMemoryTenantEventRepository();
        var good = FakeStatusReader.Source("task:1", "task:1", LiveSourceKind.DecisionBoard, "decided", "real decision");
        var bare = FakeStatusReader.Source("task:2", "task:2", LiveSourceKind.DecisionBoard, "decided", "no link decision", link: "");
        var reader = DecisionReader(good, bare);
        var job = NewJob(events, new IStatusSourceReader[] { reader });

        var res = await job.RunAsync(Tenant, User, Conversation, "Did we decide anything?", CancellationToken.None);

        res.Reply.Should().Contain("real decision").And.NotContain("no link decision");
        res.Reply.Should().Contain("Left out 1 statement\\(s\\) with no source read in this turn.");
        res.ComputedCheckOk.Should().BeTrue("the check passes on what is actually shown");
        res.Claims.Should().Be(1);
        reader.Contexts.Should().ContainSingle("there is no retry loop: a model draft is the only thing a retry could fix, and the SaaS job has none");
    }

    [Test]
    public async Task Nothing_found_is_said_as_not_found_in_the_sources_read_never_a_guess()
    {
        var events = new InMemoryTenantEventRepository();
        var job = NewJob(events, new IStatusSourceReader[] { DecisionReader(), RunReader() });

        var res = await job.RunAsync(Tenant, User, Conversation, "What's waiting on me?", CancellationToken.None);

        res.Reply.Should().StartWith("Not found in ");
        res.Reply.Should().Contain("decision board").And.Contain("workflow run events");
        res.Claims.Should().Be(0);
    }

    [Test]
    public async Task An_unreadable_source_is_reported_and_the_rest_still_answers_without_failing_the_run()
    {
        var events = new InMemoryTenantEventRepository();
        var broken = new FakeStatusReader("fake-threads", new[] { LiveSourceKind.ThreadHistory }, _ => Array.Empty<GatheredSource>()) { Throw = true };
        var logger = new CapturingLogger<StatusAnswerJob>();
        var job = NewJob(events, new IStatusSourceReader[]
        {
            broken,
            RunReader(FakeStatusReader.Source("run:r1", "run:r1", LiveSourceKind.WorkflowRuns, "completed", "D1")),
        }, logger: logger);

        var res = await job.RunAsync(Tenant, User, Conversation, "Where are we?", CancellationToken.None);

        res.Reply.Should().Contain("Could not read: thread history.");
        res.Reply.Should().Contain("D1 — completed");
        events.Appended.Should().Contain(e => e.Type == StatusEvents.AnswerCompleted);
        logger.Lines.Should().NotContain(l => l.Contains("hunter2"), "reader exception text is never logged");
    }

    [Test]
    public async Task When_no_source_could_be_read_it_says_so_instead_of_claiming_nothing_is_waiting()
    {
        var events = new InMemoryTenantEventRepository();
        var broken = new FakeStatusReader("fake", new[] { LiveSourceKind.DecisionBoard, LiveSourceKind.Approvals, LiveSourceKind.WorkflowRuns, LiveSourceKind.EventStore, LiveSourceKind.ThreadHistory, LiveSourceKind.PullRequests, LiveSourceKind.TrackerIssues },
            _ => Array.Empty<GatheredSource>()) { Throw = true };
        var res = await NewJob(events, new IStatusSourceReader[] { broken })
            .RunAsync(Tenant, User, Conversation, "What's waiting on me?", CancellationToken.None);

        res.Reply.Should().StartWith("Could not read this workspace's records");
        res.Reply.Should().NotContain("Nothing is waiting");
    }

    [Test]
    public async Task Pull_request_and_tracker_answers_say_they_come_from_recorded_events_not_a_live_fetch()
    {
        var events = new InMemoryTenantEventRepository();
        var res = await NewJob(events, new IStatusSourceReader[]
        {
            new FakeStatusReader("fake-events", new[] { LiveSourceKind.EventStore, LiveSourceKind.PullRequests, LiveSourceKind.TrackerIssues },
                _ => new[] { FakeStatusReader.Source("event:1", "event-entity:7", LiveSourceKind.PullRequests, "completed", "PR #7") }),
        }).RunAsync(Tenant, User, Conversation, "What's the status of PR #7?", CancellationToken.None);

        res.Reply.Should().Contain("recorded events only").And.Contain("not from run records or fetched live");
    }

    [Test]
    public async Task Truncated_reads_are_reported_in_the_answer()
    {
        var events = new InMemoryTenantEventRepository();
        var reader = RunReader(FakeStatusReader.Source("run:r1", "run:r1", LiveSourceKind.WorkflowRuns, "completed", "D1"));
        reader.Truncated = "Searched the newest 500 events only.";
        var res = await NewJob(events, new IStatusSourceReader[] { reader })
            .RunAsync(Tenant, User, Conversation, "Where are we?", CancellationToken.None);
        res.Reply.Should().Contain("Searched the newest 500 events only.");
    }

    [Test]
    public async Task Sources_outside_the_classified_kinds_are_not_read()
    {
        var events = new InMemoryTenantEventRepository();
        var threads = new FakeStatusReader("fake-threads", new[] { LiveSourceKind.ThreadHistory }, _ => Array.Empty<GatheredSource>());
        // "Is D15 done?" has a subject, so thread history is not among the sources to read.
        await NewJob(events, new IStatusSourceReader[] { threads, RunReader() })
            .RunAsync(Tenant, User, Conversation, "Is D15 done?", CancellationToken.None);
        threads.Contexts.Should().BeEmpty();
    }

    [Test]
    public async Task The_reader_context_carries_the_classified_subject_tokens()
    {
        var events = new InMemoryTenantEventRepository();
        var reader = RunReader();
        await NewJob(events, new IStatusSourceReader[] { reader })
            .RunAsync(Tenant, User, Conversation, "Is D15 done?", CancellationToken.None);
        reader.Contexts.Single().SubjectTokens.Should().Contain("d15");
    }

    [Test]
    public async Task An_empty_tenant_or_user_is_refused_before_anything_is_read()
    {
        var events = new InMemoryTenantEventRepository();
        var reader = RunReader();
        var job = NewJob(events, new IStatusSourceReader[] { reader });

        await FluentActions.Awaiting(() => job.RunAsync(Guid.Empty, User, Conversation, "status?", CancellationToken.None))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => job.RunAsync(Tenant, Guid.Empty, Conversation, "status?", CancellationToken.None))
            .Should().ThrowAsync<ArgumentException>();
        reader.Contexts.Should().BeEmpty();
        events.Appended.Should().BeEmpty();
    }

    [Test]
    public async Task Logs_carry_user_and_tenant_ids_only_never_the_question_email_or_token()
    {
        var events = new InMemoryTenantEventRepository();
        var logger = new CapturingLogger<StatusAnswerJob>();
        var job = NewJob(events, new IStatusSourceReader[]
        {
            RunReader(FakeStatusReader.Source("run:r1", "run:r1", LiveSourceKind.WorkflowRuns, "completed", "D1", summary: "Bearer abcdefghijklmnop123456")),
        }, logger: logger);

        await job.RunAsync(Tenant, User, Conversation,
            "Is D15 done? mail me at jane.doe@example.com with token=ghp_abcdefghijklmnop", CancellationToken.None);

        logger.Lines.Should().NotBeEmpty();
        var all = string.Join("\n", logger.Lines);
        all.Should().Contain(User.ToString("D"));
        all.Should().NotContain("jane.doe").And.NotContain("example.com").And.NotContain("ghp_")
            .And.NotContain("Is D15 done").And.NotContain("abcdefghijklmnop");
    }

    [Test]
    public async Task A_failing_event_append_does_not_withhold_the_answer()
    {
        var events = new InMemoryTenantEventRepository { FailAppends = true };
        var logger = new CapturingLogger<StatusAnswerJob>();
        var res = await NewJob(events, new IStatusSourceReader[]
        {
            RunReader(FakeStatusReader.Source("run:r1", "run:r1", LiveSourceKind.WorkflowRuns, "completed", "D1")),
        }, logger: logger).RunAsync(Tenant, User, Conversation, "Where are we?", CancellationToken.None);

        res.Reply.Should().Contain("D1 — completed");
        logger.Lines.Should().Contain(l => l.StartsWith("Warning", StringComparison.Ordinal));
    }

    [Test]
    public async Task Cancellation_propagates()
    {
        var events = new InMemoryTenantEventRepository();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var job = NewJob(events, new IStatusSourceReader[] { RunReader() });
        await FluentActions.Awaiting(() => job.RunAsync(Tenant, User, Conversation, "status?", cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Test]
    public void Event_constants_follow_AGGREGATE_ACTION_STATUS()
    {
        StatusEvents.AnswerCompleted.Should().Be("STATUS.ANSWER.COMPLETED");
        StatusEvents.StaleFlagged.Should().Be("STATUS.STALE.FLAGGED");
        foreach (var t in new[] { StatusEvents.AnswerCompleted, StatusEvents.StaleFlagged })
            t.Should().MatchRegex(@"^[A-Z][A-Z0-9_]*(\.[A-Z][A-Z0-9_]*){2,3}$");
    }
}
