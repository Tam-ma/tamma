using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Data;
using Tamma.Data.Abstractions;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Engine;

/// <summary>
/// Read-endpoint hardening for <see cref="EventRepository"/>'s correlation-id reads
/// (backing Story 4-8 replay + Story 21-4 run-detail), against the fixture's tenant
/// Postgres so the JSONB lookup + BIGSERIAL sequence exercise the real EF/Postgres path.
///
/// <para>Covers:
/// <list type="bullet">
///   <item><b>Fix C</b> — the BOUNDED overload caps the fetch and SIGNALS truncation
///     (<c>Truncated == true</c>) rather than materialising an unbounded run or silently
///     dropping the tail.</item>
///   <item><b>Fix D</b> — BOTH overloads throw <see cref="NotSupportedException"/> on
///     <see cref="Guid.Empty"/> (parity with QueryEventsAsync / QueryAgentTrailAsync — a
///     null/empty tenant must never reach a real query).</item>
/// </list></para>
/// </summary>
[TestFixture]
public class EventRepositoryCorrelationTests
{
    private IServiceScope _scope = null!;
    private IEventRepository _events = null!;
    private ITenantDbContextFactory _factory = null!;

    private static readonly DateTime Base = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [SetUp]
    public async Task SetUp()
    {
        await ApiTestFixture.ResetDatabaseAsync();
        _scope = ApiTestFixture.Factory.Services.CreateScope();
        _events = _scope.ServiceProvider.GetRequiredService<IEventRepository>();
        _factory = _scope.ServiceProvider.GetRequiredService<ITenantDbContextFactory>();
    }

    [TearDown]
    public void TearDown() => _scope?.Dispose();

    // ── Fix C: bounded fetch caps + signals truncation ────────────────────────

    [Test]
    public async Task BoundedList_OverCap_ReturnsCappedSlice_Truncated()
    {
        var tenantId = Guid.NewGuid();
        await SeedRunAsync(tenantId, "run-big", new[] { "E.1", "E.2", "E.3", "E.4", "E.5" });

        var (events, truncated) = await _events.ListByCorrelationIdAsync(tenantId, "run-big", maxEvents: 2);

        truncated.Should().BeTrue("the run (5 events) exceeds the cap of 2");
        events.Count.Should().Be(2, "the capped slice returns exactly maxEvents");
        // Oldest-first: the cap keeps the FIRST two by sequence number.
        events.Select(e => e.Type).Should().ContainInOrder("E.1", "E.2");
    }

    [Test]
    public async Task BoundedList_AtOrUnderCap_ReturnsAll_NotTruncated()
    {
        var tenantId = Guid.NewGuid();
        await SeedRunAsync(tenantId, "run-fits", new[] { "E.1", "E.2", "E.3" });

        var (events, truncated) = await _events.ListByCorrelationIdAsync(tenantId, "run-fits", maxEvents: 3);

        truncated.Should().BeFalse("3 events == the cap of 3 is not truncated");
        events.Count.Should().Be(3);
        events.Select(e => e.Type).Should().ContainInOrder("E.1", "E.2", "E.3");
    }

    // ── what one person may read, and the lookup by a tag ─────────────────────

    [Test]
    public async Task ListForReader_LeavesOutWhatThePersonMayNotRead_AndPages()
    {
        var (tenantId, person) = (Guid.NewGuid(), Guid.NewGuid());
        await EnsureTenantProvisionedAsync(tenantId);
        await using (var db = await _factory.CreateAsync(tenantId))
        {
            void Add(string type, object tags, object data) => db.DomainEvents.Add(new DomainEvent
            {
                Id = Guid.NewGuid(), Type = type, TenantId = tenantId, Metadata = "{}", Tags = JsonSerializer.Serialize(tags), Data = JsonSerializer.Serialize(data),
                CreatedAt = Base,
            });
            Add("X.OPEN", new { repository = "acme/open" }, new { });
            Add("X.ISSUE", new { issueId = "acme/open#1" }, new { });
            Add("X.MINE", new { userId = person, repository = "acme/unregistered" }, new { });
            Add("X.MINE_IN_DATA", new { userId = person }, new { repository = "acme/vault" });
            Add("X.MINE_HIDDEN", new { userId = person, repository = "Acme/Vault" }, new { });
            Add("X.THEIRS", new { userId = Guid.NewGuid() }, new { repository = "acme/open" });
            Add("X.HIDDEN", new { repository = "Acme/Vault" }, new { });
            Add("X.HIDDEN_ISSUE", new { repoKey = " ACME/vault ", issueId = "acme/vault#1" }, new { });
            // Data is encrypted in the database: the caller's check decides on these.
            Add("X.IN_DATA", new { }, new { repo = "acme/open" });
            Add("Y.OPEN", new { repository = "acme/open" }, new { });
            await db.SaveChangesAsync();
        }
        var reader = new EventReader(person, ["acme/vault"]);
        var search = new EventSearch("X.", TypeIsPrefix: true);

        var all = await _events.ListForReaderAsync(tenantId, search, reader, null, 50);
        all.Select(e => e.Type).Should().BeEquivalentTo("X.OPEN", "X.ISSUE", "X.MINE", "X.MINE_IN_DATA", "X.IN_DATA");
        all.Single(e => e.Type == "X.IN_DATA").Data.Should().Contain("acme/open", "the caller sees the plain text");
        var first = (await _events.ListForReaderAsync(tenantId, search, reader, null, 1)).Single();
        (await _events.ListForReaderAsync(tenantId, search, reader, first.SequenceNumber, 50)).Should().HaveCount(4)
            .And.NotContain(e => e.Type == first.Type);

        await using (var db = await _factory.CreateAsync(tenantId))
        {
            db.DomainEvents.Add(new DomainEvent
            {
                Id = Guid.NewGuid(), Type = "X.LATER", TenantId = tenantId, IssueNumber = 7, Metadata = "{}", Tags = """{"repository":"acme/open"}""", Data = "{}",
                CreatedAt = Base.AddHours(1),
            });
            await db.SaveChangesAsync();
        }
        (await _events.ListForReaderAsync(tenantId, search with { IssueNumber = 7 }, reader, null, 50)).Select(e => e.Type).Should().Equal("X.LATER");
        (await _events.ListForReaderAsync(tenantId, search with { From = Base, To = Base.AddHours(1) }, reader, null, 50)).Should().HaveCount(5)
            .And.NotContain(e => e.Type == "X.LATER");
    }

    [Test]
    public async Task ListRunFields_ReadsEveryEventOfTheRun_EachAnswerOnce()
    {
        var tenantId = Guid.NewGuid();
        await EnsureTenantProvisionedAsync(tenantId);
        await using (var db = await _factory.CreateAsync(tenantId))
        {
            void Add(string tags, string data) => db.DomainEvents.Add(new DomainEvent
            {
                Id = Guid.NewGuid(), Type = "X.STEP", TenantId = tenantId, Metadata = "{}", Tags = tags, Data = data, CreatedAt = Base,
            });
            Add("""{"correlationId":"run-1","repository":"acme/vault"}""", """{"note":"made up"}""");
            for (var i = 0; i < 250; i++) Add("""{"workflowInstanceId":"run-1","step":"s"}""", $$"""{"repo":"acme/open","n":{{i}}}""");
            Add("""{"workflowInstanceId":"run-1"}""", "[]");
            Add("""{"workflowInstanceId":"run-2","repository":"acme/other"}""", "{}");
            await db.SaveChangesAsync();
        }

        var byRun = await _events.ListRunFieldsAsync(tenantId, ["run-1", "run-2", "run-none"], ["repository", "repo"]);

        byRun.Keys.Should().BeEquivalentTo("run-1", "run-2");
        byRun["run-2"].Should().ContainSingle().Which.Tags.Should().Contain("acme/other");
        byRun["run-1"].Select(e => (e.Tags.Replace(" ", ""), e.Data.Replace(" ", ""))).Should().BeEquivalentTo(new[]
        {
            ("""{"repository":"acme/vault"}""", "{}"),
            ("{}", """{"repo":"acme/open"}"""),
            ("{}", "[]"),
        });
    }

    [Test]
    public async Task ListByRuns_FindsTheEventsOfEachRun_OfTheTypes()
    {
        var tenantId = Guid.NewGuid();
        await EnsureTenantProvisionedAsync(tenantId);
        await using (var db = await _factory.CreateAsync(tenantId))
        {
            foreach (var (type, run) in new[] { ("X.START", "run-1"), ("Y.START", "run-1"), ("X.STEP", "run-1"), ("X.START", "run-2"), ("X.STEP", "run-3"), ("X.START", "run-4") })
                db.DomainEvents.Add(new DomainEvent
                {
                    Id = Guid.NewGuid(), Type = type, TenantId = tenantId, Metadata = "{}", CreatedAt = Base, Data = "{}",
                    Tags = JsonSerializer.Serialize(new { workflowInstanceId = run }),
                });
            await db.SaveChangesAsync();
        }

        var starts = await _events.ListByRunsAsync(tenantId, ["run-1", "run-2", "run-3", "run-none"], ["X.START", "Y.START"]);

        starts.Keys.Should().BeEquivalentTo("run-1", "run-2");
        starts["run-1"].Select(e => e.Type).Should().BeEquivalentTo("X.START", "Y.START");
        starts["run-2"].Should().ContainSingle();
        (await _events.ListByRunsAsync(tenantId, [], ["X.START"])).Should().BeEmpty();
    }

    [TestCase("workflowInstanceId")]
    [TestCase("sessionId")]
    [TestCase("escalationId")]
    [TestCase("somethingElse")]
    public async Task ListByTag_FindsTheEventsWithTheValue(string tag)
    {
        var tenantId = Guid.NewGuid();
        await EnsureTenantProvisionedAsync(tenantId);
        await using (var db = await _factory.CreateAsync(tenantId))
        {
            foreach (var value in new[] { "one", "two" })
                db.DomainEvents.Add(new DomainEvent
                {
                    Id = Guid.NewGuid(), Type = "X.TAGGED", TenantId = tenantId, Metadata = "{}", CreatedAt = Base, Data = "{}",
                    Tags = JsonSerializer.Serialize(new Dictionary<string, string> { [tag] = value }),
                });
            await db.SaveChangesAsync();
        }

        (await _events.ListByTagAsync(tenantId, "X.TAGGED", tag, "one")).Should().ContainSingle().Which.Tags.Should().Contain("one");
    }

    // ── Fix D: empty-tenant guard on BOTH overloads ───────────────────────────

    [Test]
    public void List_EmptyTenant_Throws()
    {
        var act = async () => await _events.ListByCorrelationIdAsync(Guid.Empty, "any");
        act.Should().ThrowAsync<NotSupportedException>();
    }

    [Test]
    public void BoundedList_EmptyTenant_Throws()
    {
        var act = async () => await _events.ListByCorrelationIdAsync(Guid.Empty, "any", maxEvents: 10);
        act.Should().ThrowAsync<NotSupportedException>();
    }

    // ── helpers (mirror ReplayEndpointTests seeding) ──────────────────────────

    private async Task EnsureTenantProvisionedAsync(Guid tenantId)
    {
        var cp = _scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        if (!await cp.Tenants.IgnoreQueryFilters().AnyAsync(t => t.Id == tenantId))
        {
            cp.Tenants.Add(new Tenant
            {
                Id = tenantId,
                Name = $"Test {tenantId:N}",
                Slug = $"t-{tenantId:N}",
                Plan = "free"
            });
            await cp.SaveChangesAsync();
        }
        await ApiTestFixture.ProvisionTenantAsync(tenantId);
    }

    /// <summary>
    /// Insert a run's events one-by-one (so BIGSERIAL sequence tracks insertion order)
    /// with the correlationId stamped into Tags — the shape the correlation-id reads
    /// filter on.
    /// </summary>
    private async Task SeedRunAsync(Guid tenantId, string correlationId, string[] types)
    {
        await EnsureTenantProvisionedAsync(tenantId);

        var tags = JsonSerializer.Serialize(new Dictionary<string, string?>
        {
            ["correlationId"] = correlationId,
        });

        var i = 0;
        foreach (var type in types)
        {
            await using var db = await _factory.CreateAsync(tenantId);
            db.DomainEvents.Add(new DomainEvent
            {
                Id = Guid.NewGuid(),
                Type = type,
                TenantId = tenantId,
                Tags = tags,
                Metadata = "{\"workflowVersion\":\"1.0.0\",\"eventSource\":\"system\"}",
                Data = "{}",
                CreatedAt = Base.AddSeconds(i),
            });
            await db.SaveChangesAsync();
            i++;
        }
    }
}
