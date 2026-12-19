using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Chat;
using Tamma.Api.Services.Status;
using Tamma.Api.Services.Tasks;
using Tamma.Core.Status;
using Tamma.Data.Entities;

namespace Tamma.Api.Tests.Status;

/// <summary>
/// D15-26 — tenant isolation of the <c>status-answer</c> job. Every read is scoped to the
/// caller's tenant (and, for tasks and threads, to the caller's user): a question asked in tenant
/// A never reads, shows, or writes anything of tenant B. The in-memory repository mirrors the real
/// one: per-tenant partitions, and an empty tenant id has no read path.
/// </summary>
[TestFixture]
public sealed class StatusTenantIsolationTests
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-1111-0000-0000-000000000000");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-2222-0000-0000-000000000000");
    private static readonly Guid UserA1 = Guid.Parse("a1a1a1a1-0000-0000-0000-000000000001");
    private static readonly Guid UserA2 = Guid.Parse("a2a2a2a2-0000-0000-0000-000000000002");
    private static readonly Guid UserB1 = Guid.Parse("b1b1b1b1-0000-0000-0000-000000000001");

    private static StatusSourceContext Ctx(Guid tenant, Guid user, params string[] tokens) =>
        new(tenant, user, "run-1", Guid.NewGuid(), tokens, new StatusLinkBuilder("https://dash.example"));

    private static (InMemoryTenantEventRepository Events, StatusAnswerJob Job) BuildJob(Mock<ITaskAudienceResolver>? resolver = null)
    {
        var events = new InMemoryTenantEventRepository();
        resolver ??= new Mock<ITaskAudienceResolver>();
        var readers = new IStatusSourceReader[]
        {
            new EventStoreStatusReader(events, NullLogger<EventStoreStatusReader>.Instance),
            new TaskBoardStatusReader(new TaskInboxProjection(events, resolver.Object)),
            new ThreadHistoryStatusReader(new ChatHistoryProjection(events)),
        };
        var job = new StatusAnswerJob(readers, events,
            Options.Create(new StatusAnswerOptions { DashboardBaseUrl = "https://dash.example" }),
            NullLogger<StatusAnswerJob>.Instance);
        return (events, job);
    }

    private static void AddWorkEvent(InMemoryTenantEventRepository events, Guid tenant, string title, string workItemId, string to = "in_progress") =>
        events.Add(tenant, "WORKITEM.STATUS_CHANGED.SUCCESS",
            tags: new { tenantId = tenant.ToString("D"), issueId = workItemId },
            data: new { workItemId, key = workItemId, title, from = "todo", to });

    [Test]
    public async Task A_question_in_tenant_A_never_queries_or_shows_tenant_B()
    {
        var (events, job) = BuildJob();
        AddWorkEvent(events, TenantA, "Alpha secret roadmap", "ALPHA-1");
        AddWorkEvent(events, TenantB, "Beta confidential launch", "BETA-1");
        events.QueriedTenants.Clear();

        var res = await job.RunAsync(TenantA, UserA1, Guid.NewGuid(), "Where are we?", CancellationToken.None);

        res.Reply.Should().Contain("Alpha secret roadmap");
        res.Reply.Should().NotContain("Beta").And.NotContain("BETA-1").And.NotContain("confidential");
        events.QueriedTenants.Should().NotBeEmpty().And.OnlyContain(t => t == TenantA);
    }

    [Test]
    public async Task Events_written_by_the_job_belong_to_the_asking_tenant_only()
    {
        var (events, job) = BuildJob();
        AddWorkEvent(events, TenantA, "Alpha work", "ALPHA-1");
        AddWorkEvent(events, TenantB, "Beta work", "BETA-1");

        await job.RunAsync(TenantB, UserB1, Guid.NewGuid(), "Where are we?", CancellationToken.None);

        events.Appended.Should().NotBeEmpty().And.OnlyContain(e => e.TenantId == TenantB);
        events.Appended.Select(e => e.Tags + e.Data).Should().NotContain(s => s.Contains(TenantA.ToString("D")) || s.Contains("Alpha"));
    }

    [Test]
    public async Task The_event_reader_drops_a_row_that_does_not_belong_to_the_tenant_even_if_the_store_returns_it()
    {
        // Defence in depth: a misbehaving store returns tenant B's row for tenant A's query.
        var leaky = new Mock<Tamma.Data.Repositories.IEventRepository>();
        var foreign = new DomainEvent
        {
            Id = Guid.NewGuid(), Type = "WORKITEM.STATUS_CHANGED.SUCCESS", TenantId = TenantB, SequenceNumber = 5,
            Tags = JsonSerializer.Serialize(new { issueId = "BETA-1" }),
            Data = JsonSerializer.Serialize(new { workItemId = "BETA-1", title = "Beta confidential", to = "done" }),
            CreatedAt = DateTime.UtcNow,
        };
        var own = new DomainEvent
        {
            Id = Guid.NewGuid(), Type = "WORKITEM.STATUS_CHANGED.SUCCESS", TenantId = TenantA, SequenceNumber = 4,
            Tags = JsonSerializer.Serialize(new { issueId = "ALPHA-1" }),
            Data = JsonSerializer.Serialize(new { workItemId = "ALPHA-1", title = "Alpha work", to = "done" }),
            CreatedAt = DateTime.UtcNow,
        };
        leaky.Setup(r => r.QueryRecentExcludingTypePrefixesAsync(TenantA, It.IsAny<IReadOnlyList<string>>(), It.IsAny<int>()))
            .ReturnsAsync((IReadOnlyList<DomainEvent>)new[] { foreign, own });

        var reader = new EventStoreStatusReader(leaky.Object, NullLogger<EventStoreStatusReader>.Instance);
        var read = await reader.ReadAsync(Ctx(TenantA, UserA1), CancellationToken.None);

        read.Sources.Should().ContainSingle().Which.Title.Should().Be("Alpha work");
        read.Sources.Should().NotContain(s => s.Title.Contains("Beta"));
    }

    [Test]
    public async Task Readers_refuse_an_empty_tenant_and_read_nothing()
    {
        var (events, _) = BuildJob();
        var resolver = new Mock<ITaskAudienceResolver>(MockBehavior.Strict);
        var readers = new IStatusSourceReader[]
        {
            new EventStoreStatusReader(events, NullLogger<EventStoreStatusReader>.Instance),
            new TaskBoardStatusReader(new TaskInboxProjection(events, resolver.Object)),
            new ThreadHistoryStatusReader(new ChatHistoryProjection(events)),
        };
        foreach (var r in readers)
        {
            var read = await r.ReadAsync(Ctx(Guid.Empty, UserA1), CancellationToken.None);
            read.Sources.Should().BeEmpty(r.Name);
        }
        events.QueriedTenants.Should().BeEmpty();
    }

    [Test]
    public async Task The_event_reader_leaves_out_chat_status_and_task_traffic()
    {
        var events = new InMemoryTenantEventRepository();
        events.Add(TenantA, "CHAT.MESSAGE.RECEIVED", tags: new { userId = UserA1.ToString("D"), correlationId = Guid.NewGuid().ToString("D") },
            data: new { content = "private chat text" });
        events.Add(TenantA, StatusEvents.AnswerCompleted, tags: new { workflowId = "status-run", correlationId = "status-run" });
        events.Add(TenantA, "TASK.ASSIGNED.SUCCESS", tags: new { sessionId = Guid.NewGuid().ToString("D"), issueId = "x/y#1" });
        AddWorkEvent(events, TenantA, "Real work", "ALPHA-2");

        var read = await new EventStoreStatusReader(events, NullLogger<EventStoreStatusReader>.Instance)
            .ReadAsync(Ctx(TenantA, UserA1), CancellationToken.None);

        read.Sources.Should().ContainSingle().Which.Title.Should().Be("Real work");
    }

    [Test]
    public async Task The_task_board_is_scoped_to_the_tenant_and_to_what_the_user_may_see()
    {
        var sessionA = Guid.NewGuid();
        var sessionB = Guid.NewGuid();
        var resolver = new Mock<ITaskAudienceResolver>();
        // Only UserA1 may see tenant A's task; nobody in tenant A may see tenant B's.
        resolver.Setup(r => r.CanSeeAsync(UserA1, It.Is<TaskRef>(t => t.TenantId == TenantA))).ReturnsAsync(true);
        resolver.Setup(r => r.CanSeeAsync(UserA2, It.IsAny<TaskRef>())).ReturnsAsync(false);
        resolver.Setup(r => r.CanSeeAsync(It.IsAny<Guid>(), It.Is<TaskRef>(t => t.TenantId == TenantB))).ReturnsAsync(false);
        resolver.Setup(r => r.EligibleAudienceAsync(It.IsAny<TaskRef>(), It.IsAny<string>()))
            .ReturnsAsync(new[] { new AudienceMember(UserA1, "member") });

        var events = new InMemoryTenantEventRepository();
        events.Add(TenantA, TaskEvents.Assigned,
            tags: new { sessionId = sessionA.ToString("D"), issueId = "acme/web#1" },
            data: new { roleWire = "member", basis = "repo-access", audienceUserIds = new[] { UserA1.ToString("D") } });
        events.Add(TenantB, TaskEvents.Assigned,
            tags: new { sessionId = sessionB.ToString("D"), issueId = "beta/app#9" },
            data: new { roleWire = "member", basis = "repo-access", audienceUserIds = new[] { UserB1.ToString("D") } });

        var reader = new TaskBoardStatusReader(new TaskInboxProjection(events, resolver.Object));

        var asA1 = await reader.ReadAsync(Ctx(TenantA, UserA1), CancellationToken.None);
        asA1.Sources.Should().ContainSingle();
        asA1.Sources[0].SourceId.Should().Be($"task:{sessionA:D}");
        asA1.Sources[0].Link.Should().Be($"https://dash.example/tasks?session={sessionA:D}");
        asA1.Sources[0].State.Should().Be("pending");
        asA1.Sources[0].WaitingOn.Should().Contain("member");
        asA1.Sources.Should().NotContain(s => s.Summary.Contains("beta") || s.Title.Contains("beta"));

        (await reader.ReadAsync(Ctx(TenantA, UserA2), CancellationToken.None)).Sources.Should().BeEmpty("A2 may not see A1's task");
        events.QueriedTenants.Should().OnlyContain(t => t == TenantA);
    }

    [Test]
    public async Task Thread_history_is_per_tenant_and_per_user_and_leaves_out_the_current_conversation()
    {
        var convA1 = Guid.NewGuid();
        var convCurrent = Guid.NewGuid();
        var events = new InMemoryTenantEventRepository();
        var recorder = new EventStoreChatTranscriptRecorder(events);
        await recorder.RecordUserTurnAsync(new ChatTurnContext(TenantA, UserA1, convA1), "A1 earlier chat about D15");
        await recorder.RecordUserTurnAsync(new ChatTurnContext(TenantA, UserA2, Guid.NewGuid()), "A2 private chat about D15");
        await recorder.RecordUserTurnAsync(new ChatTurnContext(TenantB, UserB1, Guid.NewGuid()), "B1 private chat about D15");
        await recorder.RecordUserTurnAsync(new ChatTurnContext(TenantA, UserA1, convCurrent), "is D15 done?");

        var reader = new ThreadHistoryStatusReader(new ChatHistoryProjection(events));
        var ctx = new StatusSourceContext(TenantA, UserA1, "run-1", convCurrent, Array.Empty<string>(),
            new StatusLinkBuilder("https://dash.example"));
        var read = await reader.ReadAsync(ctx, CancellationToken.None);

        read.Sources.Should().ContainSingle();
        read.Sources[0].Summary.Should().Contain("A1 earlier chat");
        read.Sources[0].Link.Should().Be($"https://dash.example/chat?conversation={convA1:D}");
        read.Sources.Should().NotContain(s => s.Summary.Contains("A2") || s.Summary.Contains("B1"));
    }

    [Test]
    public async Task Two_tenants_asking_the_same_question_each_get_only_their_own_answer()
    {
        var (events, job) = BuildJob();
        AddWorkEvent(events, TenantA, "Alpha feature", "SAME-1", to: "done");
        AddWorkEvent(events, TenantB, "Beta feature", "SAME-1", to: "blocked");

        var a = await job.RunAsync(TenantA, UserA1, Guid.NewGuid(), "Is SAME-1 done?", CancellationToken.None);
        var b = await job.RunAsync(TenantB, UserB1, Guid.NewGuid(), "Is SAME-1 done?", CancellationToken.None);

        a.Reply.Should().Contain("Alpha feature").And.NotContain("Beta feature");
        b.Reply.Should().Contain("Beta feature").And.NotContain("Alpha feature");
        a.Reply.Should().Contain("](https://dash.example/events/").And.NotContain("/api/").And.NotContain(TenantB.ToString());
        b.Reply.Should().Contain("](https://dash.example/events/").And.NotContain("/api/").And.NotContain(TenantA.ToString());
    }
}
