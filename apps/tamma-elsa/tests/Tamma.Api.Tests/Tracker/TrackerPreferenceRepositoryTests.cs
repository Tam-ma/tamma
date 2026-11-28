using FluentAssertions;
using Npgsql;
using NUnit.Framework;
using Tamma.Api.Tests.Documents;
using Tamma.Core;
using Tamma.Data.Entities;
using Tamma.Data.Pooling;
using Tamma.Data.Repositories;
using Testcontainers.PostgreSql;

namespace Tamma.Api.Tests.Tracker;

/// <summary>
/// Story 44-1 AC6 — the parallel never-joined mode surfaces of
/// <see cref="TrackerPreferenceRepository"/>: a user-plane row is invisible to
/// every tenant-plane method and vice versa (each predicate pins the opposite
/// principal key to NULL, the <c>AcceptanceRulesRepository</c> contract), the
/// upsert routes strictly by which key is set, and the mismatched-surface
/// calls are rejected before any SQL runs.
///
/// <para>REQUIRES DOCKER to run (CI-verified).</para>
/// </summary>
[TestFixture]
[Category("Docker")]
public class TrackerPreferenceRepositoryTests
{
    private PostgreSqlContainer _postgres = null!;
    private string _baseConnectionString = null!;
    private Guid _tenantId;
    private string _schema = null!;
    private TrackerPreferenceRepository _repository = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _postgres = new PostgreSqlBuilder()
            .WithImage("postgres:17-alpine")
            .WithDatabase("tracker_prefs_test")
            .WithUsername("tamma")
            .WithPassword("tamma")
            .Build();
        await _postgres.StartAsync();
        _baseConnectionString = _postgres.GetConnectionString();

        _tenantId = Guid.NewGuid();
        _schema = TenantNaming.SchemaName(_tenantId);
        await new EfTenantDbMigrator().MigrateTenantAppAsync(CsFor(_schema));

        _repository = new TrackerPreferenceRepository(
            new DocumentTestData.SchemaRoutingFactory(_baseConnectionString).Map(_tenantId, _schema),
            new DocumentTestData.FakeTenantContext(_tenantId));
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown() => await _postgres.DisposeAsync();

    [SetUp]
    public async Task ClearTable()
    {
        await using var conn = new NpgsqlConnection(CsFor(_schema));
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"TRUNCATE TABLE {_schema}.tracker_preferences;", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private string CsFor(string schema) =>
        new NpgsqlConnectionStringBuilder(_baseConnectionString) { SearchPath = schema }
            .ConnectionString;

    [Test]
    public async Task IndependentTenantRevisionsRejectOnlyTheStaleWriter()
    {
        var other = Guid.NewGuid();
        var schema = TenantNaming.SchemaName(other);
        await new EfTenantDbMigrator().MigrateTenantAppAsync(CsFor(schema));
        var second = new TrackerPreferenceRepository(
            new DocumentTestData.SchemaRoutingFactory(_baseConnectionString).Map(other, schema),
            new DocumentTestData.FakeTenantContext(other));
        var actor = Guid.NewGuid();
        await _repository.UpsertForTenantAsync(new TrackerPreference { TenantId = _tenantId, DefaultKind = "story" }, actor);
        await second.UpsertForTenantAsync(new TrackerPreference { TenantId = other, DefaultKind = "epic" }, actor);
        await _repository.UpsertForTenantAsync(new TrackerPreference { TenantId = _tenantId, DefaultKind = "task" }, actor, 1);

        Assert.ThrowsAsync<TammaError>(() => _repository.DeleteByTenantAsync(_tenantId, 1));
        var first = await _repository.GetByTenantAsync(_tenantId);
        first!.Version.Should().Be(2);
        first.DefaultKind.Should().Be("task");
        var unchanged = await second.GetByTenantAsync(other);
        unchanged!.Version.Should().Be(1);
        unchanged.DefaultKind.Should().Be("epic");
        (await second.DeleteByTenantAsync(other, 1)).Should().BeTrue();
    }

    [Test]
    public async Task Planes_never_join()
    {
        var userId = Guid.NewGuid();
        var tenantId = _tenantId;

        await _repository.UpsertAsync(new TrackerPreference
        {
            UserId = userId,
            DefaultKind = "story",
        });
        await _repository.UpsertForTenantAsync(new TrackerPreference
        {
            TenantId = tenantId,
            DefaultKind = "epic",
        });

        // The user row is invisible to the tenant surface and vice versa —
        // even when handed the "wrong" id, the opposite-key-NULL predicate
        // returns nothing rather than silently crossing planes.
        (await _repository.GetAsync(userId))!.DefaultKind.Should().Be("story");
        (await _repository.GetByTenantAsync(tenantId))!.DefaultKind.Should().Be("epic");
        Assert.ThrowsAsync<InvalidOperationException>(() => _repository.GetByTenantAsync(userId));
        (await _repository.GetAsync(tenantId)).Should().BeNull(
            "a tenant-plane row must be unreachable through the user plane");

        Assert.ThrowsAsync<InvalidOperationException>(() => _repository.DeleteByTenantAsync(userId));
        (await _repository.GetAsync(userId)).Should().NotBeNull();
    }

    [Test]
    public async Task Upsert_creates_then_updates_and_bumps_version()
    {
        var userId = Guid.NewGuid();

        var (created, wasCreated) = await _repository.UpsertAsync(
            new TrackerPreference { UserId = userId, BoardGroupBy = "status" });
        wasCreated.Should().BeTrue();
        created.Version.Should().Be(1);

        var (updated, wasCreatedAgain) = await _repository.UpsertAsync(
            new TrackerPreference { UserId = userId, BoardGroupBy = "kind" });
        wasCreatedAgain.Should().BeFalse();
        updated.Version.Should().Be(2);
        updated.BoardGroupBy.Should().Be("kind");
    }

    [Test]
    public async Task Junk_DefaultKind_is_a_typed_error_not_a_db_check_violation()
    {
        var userId = Guid.NewGuid();

        var junk = () => _repository.UpsertAsync(new TrackerPreference
        {
            UserId = userId,
            DefaultKind = "sprinting", // not a WorkItemKind wire
        });
        (await junk.Should().ThrowExactlyAsync<TammaError>(
                "junk must fail loud at the wire boundary, never as raw 23514 off "
                + "ck_tracker_preferences_default_kind"))
            .Which.Code.Should().Be("TRACKER.UNKNOWN_KIND");
        (await _repository.GetAsync(userId)).Should().BeNull("nothing may reach the database");

        // The tenant surface routes through the same choke point.
        var tenantJunk = () => _repository.UpsertForTenantAsync(new TrackerPreference
        {
            TenantId = _tenantId,
            DefaultKind = "bug", // TriageIssueType's axis, not WorkItemKind's
        });
        (await tenantJunk.Should().ThrowExactlyAsync<TammaError>())
            .Which.Code.Should().Be("TRACKER.UNKNOWN_KIND");

        // Null stays a valid "no default" fact; a valid wire passes.
        var (row, _) = await _repository.UpsertAsync(new TrackerPreference { UserId = userId });
        row.DefaultKind.Should().BeNull();
        var (updated, _) = await _repository.UpsertAsync(new TrackerPreference
        {
            UserId = userId,
            DefaultKind = "spike",
        });
        updated.DefaultKind.Should().Be("spike");
    }

    [Test]
    public async Task Concurrent_first_upserts_for_one_principal_converge_on_a_single_row()
    {
        // Two (here: eight) concurrent FIRST upserts race the
        // check-then-insert window; losers hit UX_tracker_preferences_principal
        // and must retry as an update of the winner's row — never surface the
        // raw DbUpdateException.
        var userId = Guid.NewGuid();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            _repository.UpsertAsync(new TrackerPreference
            {
                UserId = userId,
                BoardGroupBy = $"group-{i}",
            })));

        results.Count(r => r.WasCreated).Should().Be(1,
            "exactly one racer may insert; every loser reports an update of the winner's row");
        results.Select(r => r.Entity.Id).Distinct().Should().HaveCount(1);

        var final = await _repository.GetAsync(userId);
        final.Should().NotBeNull();
        // NOTE UPDATED 2026-07-29 (44-2 review MAJOR-2): Version IS now an EF
        // concurrency token — the "deferred to the model-config lane" note this
        // comment used to carry has been actioned. Convergence still holds and
        // NOTHING here throws, because these racers pass NO expectedVersion:
        // a caller that opted out of the precondition gets the documented
        // upsert semantics (retry once against the winner's row), not a 409.
        // Version can still be < 8 — a retried racer re-reads and re-bumps, so
        // increments are not one-per-call. What a supplied precondition does
        // instead is pinned by
        // TrackerEndpointsTests.Concurrent_preference_puts_with_the_same_if_match_produce_exactly_one_winner.
        final!.Version.Should().BeGreaterThanOrEqualTo(1);
    }

    [Test]
    public async Task Mismatched_surface_calls_are_rejected_before_any_sql_runs()
    {
        var wrongPlaneForUser = () => _repository.UpsertAsync(
            new TrackerPreference { TenantId = Guid.NewGuid() });
        await wrongPlaneForUser.Should().ThrowAsync<ArgumentException>();

        var wrongPlaneForTenant = () => _repository.UpsertForTenantAsync(
            new TrackerPreference { UserId = Guid.NewGuid() });
        await wrongPlaneForTenant.Should().ThrowAsync<ArgumentException>();
    }
}
