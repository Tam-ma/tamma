using FluentAssertions;
using Moq;
using Npgsql;
using NUnit.Framework;
using Tamma.Api.Dtos.Tracker;
using Tamma.Api.Services.Tracker;
using Tamma.Api.Tests.Documents;
using Tamma.Core.Tracking;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Pooling;
using Tamma.Data.Repositories;
using Testcontainers.PostgreSql;

namespace Tamma.Api.Tests.Tracker;

/// <summary>
/// Story 44-4 AC8 — SQL-computed iteration summary returning committed count,
/// per-<see cref="WorkItemStatusCategory"/> counts and <c>Estimate</c> sums
/// (derived via <see cref="WorkItemStatusCategoryExtensions.Category"/>, never
/// a hardcoded status set), <c>EstimateScale</c>, and <c>CapacityPoints</c> in
/// one constant-count SQL query.
///
/// <para>REQUIRES DOCKER.</para>
/// </summary>
[TestFixture]
[Category("Docker")]
public class SummaryTests
{
    private PostgreSqlContainer _postgres = null!;
    private string _baseConnectionString = null!;
    private Guid _tenantId;
    private string _schema = null!;

    private RankMoveTests.SqlCountingInterceptor _interceptor = null!;
    private RankMoveTests.CountingTenantDbContextFactory _factory = null!;
    private DocumentTestData.FakeTenantContext _tenantContext = null!;
    private ProjectRepository _projects = null!;
    private IterationRepository _iterations = null!;
    private WorkItemRepository _workItems = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _postgres = new PostgreSqlBuilder()
            .WithImage("postgres:17-alpine")
            .WithDatabase("tracker_summary_test")
            .WithUsername("tamma")
            .WithPassword("tamma")
            .Build();
        await _postgres.StartAsync();
        _baseConnectionString = _postgres.GetConnectionString();

        _tenantId = Guid.NewGuid();
        _schema = TenantNaming.SchemaName(_tenantId);
        await new EfTenantDbMigrator().MigrateTenantAppAsync(CsFor(_schema));

        _interceptor = new RankMoveTests.SqlCountingInterceptor();
        _factory = new RankMoveTests.CountingTenantDbContextFactory(_baseConnectionString, _tenantId, _schema, _interceptor);
        _tenantContext = new DocumentTestData.FakeTenantContext(_tenantId);
        _projects = new ProjectRepository(_factory, _tenantContext);
        _iterations = new IterationRepository(_factory, _tenantContext);
        _workItems = new WorkItemRepository(_factory, _tenantContext);
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown() => await _postgres.DisposeAsync();

    [SetUp]
    public async Task ClearTables()
    {
        await using var conn = new NpgsqlConnection(CsFor(_schema));
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"""
            TRUNCATE TABLE {_schema}.work_item_relations, {_schema}.work_items,
                           {_schema}.iterations, {_schema}.projects,
                           {_schema}.tracker_preferences CASCADE;
            """, conn);
        await cmd.ExecuteNonQueryAsync();
        _interceptor.Reset();
    }

    private string CsFor(string schema) =>
        new NpgsqlConnectionStringBuilder(_baseConnectionString) { SearchPath = schema }.ConnectionString;

    private IterationService Service() => new(_projects, _iterations, _workItems, WorkItemVisibilityTests.Unlimited(_projects, _tenantContext), _tenantContext);

    [Test]
    public async Task Counts_and_estimate_sums_are_sql_computed()
    {
        var project = await _projects.CreateAsync(new ProjectEntity
        {
            Key = "TAM",
            Name = "Summary project",
            EstimateScale = "fibonacci",
        });
        var iter = await Service().CreateAsync(
            project.Id, new CreateIterationRequest("Sprint 1", null, null, "active", 21m));

        // Seed items spanning ALL status categories, including all three `started`
        // statuses (`in_progress`, `in_review`, `blocked`) to prove WorkItemStatus.Category()
        // aggregates them together.
        var items = new (string Status, decimal? Estimate)[]
        {
            ("backlog", 2m),
            ("ready", 3m),
            ("in_progress", 5m),
            ("in_review", 3m),
            ("blocked", 2m),
            ("done", 8m),
            ("cancelled", 1m),
            ("triage", null),
        };
        foreach (var (status, est) in items)
        {
            await _workItems.CreateAsync(new WorkItemEntity
            {
                ProjectId = project.Id,
                Kind = "task",
                Status = status,
                Title = $"item-{status}",
                Estimate = est,
                IterationId = iter.Id,
            });
        }

        _interceptor.Reset();
        var summary = await Service().GetSummaryAsync(iter.Id, null);
        var commands = _interceptor.AllCommands;

        commands.Should().HaveCount(1, "AC8: iteration summary must be computed in ONE SQL statement");
        summary.Should().NotBeNull();
        summary!.EstimateScale.Should().Be("fibonacci");
        summary.CapacityPoints.Should().Be(21m);
        summary.CommittedCount.Should().Be(8);
        summary.TotalEstimate.Should().Be(24m);

        var byCat = summary.ByCategory.ToDictionary(c => c.Category);
        byCat[WorkItemStatusCategory.Triage.ToWire()].Should().BeEquivalentTo(new { Count = 1, EstimateSum = 0m });
        byCat[WorkItemStatusCategory.Backlog.ToWire()].Should().BeEquivalentTo(new { Count = 1, EstimateSum = 2m });
        byCat[WorkItemStatusCategory.Unstarted.ToWire()].Should().BeEquivalentTo(new { Count = 1, EstimateSum = 3m });
        byCat[WorkItemStatusCategory.Started.ToWire()].Should().BeEquivalentTo(new { Count = 3, EstimateSum = 10m });
        byCat[WorkItemStatusCategory.Completed.ToWire()].Should().BeEquivalentTo(new { Count = 1, EstimateSum = 8m });
        byCat[WorkItemStatusCategory.Cancelled.ToWire()].Should().BeEquivalentTo(new { Count = 1, EstimateSum = 1m });
    }

    /// <summary>
    /// For a person the project is read first, to decide what they may see. That costs the same for
    /// one item as for many items in several projects, and the summary itself stays one statement.
    /// </summary>
    [TestCase("owner")]
    [TestCase("reader")]
    [TestCase("assignee")]
    public async Task A_persons_reads_do_not_grow_with_items_or_projects(string who)
    {
        var org = new WorkItemVisibilityTests.Organization { Tenant = _tenantId };
        var person = org.Person(who);
        // A new one each time, as in a request.
        IterationService Iterations() => new(_projects, _iterations, _workItems, org.Visibility(_projects, _tenantContext), _tenantContext);
        TrackerService Tracker() => new(
            _projects, _workItems, new TrackerPreferenceRepository(_factory, _tenantContext), org.Visibility(_projects, _tenantContext), _tenantContext);

        async Task<IterationEntity> ProjectAsync(string key, Guid? repository, int items)
        {
            var project = await _projects.CreateAsync(
                new ProjectEntity { Key = key, Name = key, EstimateScale = "fibonacci", RepositoryId = repository });
            var iteration = await _iterations.CreateAsync(
                new IterationEntity { ProjectId = project.Id, Name = key, Status = "active" });
            await ItemsAsync(iteration, items);
            return iteration;
        }
        async Task ItemsAsync(IterationEntity iteration, int count)
        {
            for (var n = 0; n < count; n++)
            {
                await _workItems.CreateAsync(new WorkItemEntity
                {
                    ProjectId = iteration.ProjectId, Kind = "task", Status = "backlog", Title = $"item {n}", Estimate = 1,
                    IterationId = iteration.Id, CreatedByUserId = org.Creator, AssigneeUserId = org.Assignee,
                });
            }
        }
        async Task<(IReadOnlyList<string> Summary, IReadOnlyList<string> List)> ReadAsync(IterationEntity iteration, int inSprint, int inAll)
        {
            _interceptor.Reset();
            (await Iterations().GetSummaryAsync(iteration.Id, person))!.CommittedCount.Should().Be(inSprint);
            var summary = _interceptor.AllCommands.ToList();
            _interceptor.Reset();
            (await Tracker().ListWorkItemsAsync(new WorkItemListQuery { Limit = 100 }, person)).Items.Should().HaveCount(inAll);
            return (summary, _interceptor.AllCommands.ToList());
        }

        var sprint = await ProjectAsync("ONE", org.Repository, 1);
        var one = await ReadAsync(sprint, 1, 1);

        await ItemsAsync(sprint, 6);
        await ProjectAsync("TWO", org.Repository, 5);
        await ProjectAsync("THR", org.Repository, 5);
        await ProjectAsync("FOU", null, 5);
        var many = await ReadAsync(sprint, 7, 22);

        one.Summary.Where(sql => sql.Contains("work_items")).Should().ContainSingle("the summary itself is one statement");
        many.Summary.Should().Equal(one.Summary, "neither items nor projects may add a statement to the summary");
        many.List.Should().HaveCount(one.List.Count, "neither items nor projects may add a statement to a list");
        org.Repositories.Verify(
            r => r.GetUserRepoScopeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.AtMostOnce(), "the person's access is read once, not per item or project");
    }
}
