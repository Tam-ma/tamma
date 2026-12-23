using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NUnit.Framework;
using Tamma.Api.Tests.Infrastructure;
using Tamma.Core.StatusAnswer;
using Tamma.Data;
using Tamma.Data.Abstractions;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Testcontainers.PostgreSql;

namespace Tamma.Api.Tests.StatusAnswer;

/// <summary>
/// D15-26 — the status read against the real <see cref="EventRepository"/> on Postgres: chat traffic is
/// left out in the query, so it never uses up the window; the tenant fence holds; an empty tenant has no read path.
/// </summary>
[TestFixture]
public sealed class StatusAnswerRecentEventsQueryTests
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

    [Test]
    public async Task The_exclusion_runs_in_SQL_and_the_window_is_filled_with_real_events_not_chat_traffic()
    {
        var real = await SeedAsync(TenantA, "WORKITEM.STATUS_CHANGED.SUCCESS",
            tags: """{"issueId":"D1"}""", data: """{"workItemId":"D1","title":"Real work","to":"done"}""");
        // More chat rows than the window holds, all newer than the real event.
        for (var i = 0; i < StatusAnswerPolicy.EventRows + 25; i++)
            await SeedAsync(TenantA, i % 2 == 0 ? "CHAT.MESSAGE.RECEIVED" : "CHAT.MESSAGE.SENT");
        await SeedAsync(TenantA, "STATUS.ANSWER.COMPLETED");
        await SeedAsync(TenantA, "TASK.ASSIGNED.SUCCESS");
        await SeedAsync(TenantA, "CHANNEL.MESSAGE.RECEIVED");

        var rows = await _repo.QueryRecentExcludingTypePrefixesAsync(TenantA, StatusAnswerPolicy.SkippedEventPrefixes, StatusAnswerPolicy.EventRows);
        rows.Should().ContainSingle().Which.SequenceNumber.Should().Be(real.SequenceNumber);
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

        (await _repo.QueryRecentExcludingTypePrefixesAsync(TenantA, StatusAnswerPolicy.SkippedEventPrefixes, 10))
            .Should().ContainSingle().Which.TenantId.Should().Be(TenantA);
    }

    [Test]
    public async Task Events_by_tag_are_the_exact_matches_of_one_type_in_one_organization_newest_first()
    {
        await SeedAsync(TenantA, "APPROVAL.REQUESTED", """{"sessionId":"s-1","issueId":"acme/web#1"}""");
        await SeedAsync(TenantA, "APPROVAL.REQUESTED", """{"sessionId":"s-1","issueId":"acme/web#2"}""");
        await SeedAsync(TenantA, "APPROVAL.REQUESTED", """{"sessionId":"s-10"}""");
        await SeedAsync(TenantA, "APPROVAL.REQUESTED");
        await SeedAsync(TenantA, "APPROVAL.PROVIDED", """{"sessionId":"s-1"}""");
        await SeedAsync(TenantB, "APPROVAL.REQUESTED", """{"sessionId":"s-1"}""");

        var rows = await _repo.ListByTagAsync(TenantA, "APPROVAL.REQUESTED", "sessionId", "s-1");

        rows.Should().HaveCount(2).And.OnlyContain(r => r.TenantId == TenantA);
        rows[0].Tags.Should().Contain("acme/web#2");
        rows[1].Tags.Should().Contain("acme/web#1");
    }

    [Test]
    public async Task An_empty_tenant_has_no_read_path()
    {
        await FluentActions.Awaiting(() => _repo.ListByTagAsync(Guid.Empty, "APPROVAL.REQUESTED", "sessionId", "s-1"))
            .Should().ThrowAsync<NotSupportedException>();
        await FluentActions.Awaiting(() => _repo.QueryRecentExcludingTypePrefixesAsync(Guid.Empty, new[] { "CHAT." }, 10))
            .Should().ThrowAsync<NotSupportedException>();
    }
}
