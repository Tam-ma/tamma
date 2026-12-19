using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NUnit.Framework;
using Tamma.Api.Services.Status;
using Tamma.Api.Tests.Infrastructure;
using Tamma.Core.Status;
using Tamma.Data;
using Tamma.Data.Abstractions;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Testcontainers.PostgreSql;

namespace Tamma.Api.Tests.Status;

/// <summary>
/// D15-26 — the event reader against the REAL <see cref="EventRepository"/> on Postgres (the
/// in-memory double cannot prove the SQL): the exclusion happens in the query, the 500-row window
/// is filled with real events rather than chat traffic, the tenant fence holds, and an empty
/// tenant has no read path.
/// </summary>
[TestFixture]
public sealed class StatusEventStoreRealQueryTests
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-5555-0000-0000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-5555-0000-0000-000000000002");

    private PostgreSqlContainer _postgres = null!;
    private DbContextOptions<TenantDbContext> _options = null!;
    private EventRepository _repo = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _postgres = new PostgreSqlBuilder()
            .WithImage("postgres:17-alpine")
            .WithDatabase("status_answer_test")
            .WithUsername("tamma")
            .WithPassword("tamma")
            .Build();
        await _postgres.StartAsync();

        _options = new DbContextOptionsBuilder<TenantDbContext>().UseNpgsql(_postgres.GetConnectionString()).Options;
        await using (var db = new TestTenantDbContext(_options, TenantA))
            await db.Database.EnsureCreatedAsync();

        ITenantDbContextFactory factory = new TestTenantDbContextFactory(_options);
        _repo = new EventRepository(factory, new TenantContext(), platformEvents: null);
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_postgres is not null) await _postgres.DisposeAsync();
    }

    [SetUp]
    public async Task SetUp()
    {
        await using var conn = new NpgsqlConnection(_postgres.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "TRUNCATE TABLE domain_events;";
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<DomainEvent> SeedAsync(Guid tenant, string type, string tags = "{}", string data = "{}")
    {
        var evt = new DomainEvent
        {
            Id = Guid.NewGuid(),
            Type = type,
            TenantId = tenant,
            Tags = tags,
            Data = data,
            CreatedAt = DateTime.UtcNow,
        };
        return await _repo.AppendAsync(evt);
    }

    private EventStoreStatusReader Reader() => new(_repo, NullLogger<EventStoreStatusReader>.Instance);

    private static StatusSourceContext Ctx(Guid tenant, params string[] tokens) =>
        new(tenant, Guid.NewGuid(), "run-1", Guid.NewGuid(), tokens, new StatusLinkBuilder("https://dash.example"));

    [Test]
    public async Task The_exclusion_runs_in_SQL_and_the_window_is_filled_with_real_events_not_chat_traffic()
    {
        var real = await SeedAsync(TenantA, "WORKITEM.STATUS_CHANGED.SUCCESS",
            tags: """{"issueId":"D1"}""", data: """{"workItemId":"D1","title":"Real work","to":"done"}""");
        // More chat rows than the window holds, all newer than the real event.
        for (var i = 0; i < EventStoreStatusReader.EventRows + 25; i++)
            await SeedAsync(TenantA, i % 2 == 0 ? "CHAT.MESSAGE.RECEIVED" : "CHAT.MESSAGE.SENT");
        await SeedAsync(TenantA, "STATUS.ANSWER.COMPLETED");
        await SeedAsync(TenantA, "TASK.ASSIGNED.SUCCESS");
        await SeedAsync(TenantA, "APPROVAL.REQUESTED.SUCCESS");
        await SeedAsync(TenantA, "CHANNEL.MESSAGE.RECEIVED");

        var rows = await _repo.QueryRecentExcludingTypePrefixesAsync(TenantA, EventStoreStatusReader.SkippedPrefixes, EventStoreStatusReader.EventRows);
        rows.Should().ContainSingle().Which.SequenceNumber.Should().Be(real.SequenceNumber);

        var read = await Reader().ReadAsync(Ctx(TenantA), CancellationToken.None);
        read.Sources.Should().ContainSingle().Which.Title.Should().Be("Real work");
        read.Sources[0].Link.Should().Be($"https://dash.example/events/{real.SequenceNumber}");
        read.TruncationNote.Should().BeNull();
    }

    [Test]
    public async Task Rows_come_back_newest_first_capped_at_the_limit_and_underscore_in_a_prefix_is_not_a_wildcard()
    {
        for (var i = 0; i < 5; i++) await SeedAsync(TenantA, "WORKITEM.UPDATED.SUCCESS");
        await SeedAsync(TenantA, "ISSUE_STATUS.CHANGED.SUCCESS");
        await SeedAsync(TenantA, "ISSUEXSTATUS.CHANGED.SUCCESS");

        var rows = await _repo.QueryRecentExcludingTypePrefixesAsync(TenantA, new[] { "ISSUE_STATUS." }, 3);

        rows.Should().HaveCount(3);
        rows.Select(r => r.SequenceNumber).Should().BeInDescendingOrder();
        rows[0].Type.Should().Be("ISSUEXSTATUS.CHANGED.SUCCESS", "'_' in the prefix matches only '_'");
        rows.Should().NotContain(r => r.Type == "ISSUE_STATUS.CHANGED.SUCCESS");
    }

    [Test]
    public async Task The_query_never_returns_another_tenants_rows()
    {
        await SeedAsync(TenantA, "WORKITEM.STATUS_CHANGED.SUCCESS", """{"issueId":"D15"}""", """{"workItemId":"D15","title":"A work","to":"done"}""");
        await SeedAsync(TenantB, "WORKITEM.STATUS_CHANGED.SUCCESS", """{"issueId":"D15"}""", """{"workItemId":"D15","title":"B secret work","to":"done"}""");

        var read = await Reader().ReadAsync(Ctx(TenantA, "d15"), CancellationToken.None);

        read.Sources.Should().ContainSingle().Which.Title.Should().Be("A work");
        var readB = await Reader().ReadAsync(Ctx(TenantB, "d15"), CancellationToken.None);
        readB.Sources.Should().ContainSingle().Which.Title.Should().Be("B secret work");
    }

    [Test]
    public async Task An_empty_tenant_has_no_read_path()
    {
        await FluentActions.Awaiting(() => _repo.QueryRecentExcludingTypePrefixesAsync(Guid.Empty, new[] { "CHAT." }, 10))
            .Should().ThrowAsync<NotSupportedException>();
        // The reader itself returns nothing for an empty tenant without touching the store.
        (await Reader().ReadAsync(Ctx(Guid.Empty), CancellationToken.None)).Sources.Should().BeEmpty();
    }

    [Test]
    public async Task A_run_start_and_completion_on_the_real_store_are_one_entity_reported_as_completed()
    {
        var corr = Guid.NewGuid().ToString("D");
        await SeedAsync(TenantA, "AGENT.RUN.STARTED", $$"""{"correlationId":"{{corr}}"}""", """{"workItemId":"D15-26","title":"D15-26 status answer"}""");
        var done = await SeedAsync(TenantA, "AGENT.RUN.SUCCESS", $$"""{"correlationId":"{{corr}}"}""", "{}");

        var read = await Reader().ReadAsync(Ctx(TenantA, "d15"), CancellationToken.None);
        var claim = StatusReconciler.Reconcile(read.Sources, new[] { "workflow run events" }).Claims.Single();

        claim.State.Should().Be("completed");
        claim.SourceLink.Should().Be($"https://dash.example/events/{done.SequenceNumber}");
    }
}
