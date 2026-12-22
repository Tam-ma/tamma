using FluentAssertions;
using Npgsql;
using NUnit.Framework;
using Tamma.Api.Dtos.Tracker;
using Tamma.Api.Services.Tracker;
using Tamma.Api.Tests.Documents;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Pooling;
using Tamma.Data.Repositories;
using Testcontainers.PostgreSql;

namespace Tamma.Api.Tests.Tracker;

/// <summary>
/// The work item rule inside the real queries: lists, boards, subtrees, child counts and iteration
/// totals, with the real access resolver (see <see cref="WorkItemVisibilityTests"/>).
/// </summary>
[TestFixture]
[Category("Docker")]
public class WorkItemVisibilityPostgresTests
{
    private PostgreSqlContainer _postgres = null!;
    private WorkItemVisibilityTests.Organization _org = null!;
    private DocumentTestData.FakeTenantContext _tenant = null!;
    private ProjectRepository _projects = null!;
    private WorkItemRepository _items = null!;
    private IterationRepository _iterations = null!;
    private TrackerPreferenceRepository _preferences = null!;
    private ProjectEntity _restricted = null!;
    private ProjectEntity _open = null!;
    private ProjectEntity _unknown = null!;
    private IterationEntity _iteration = null!;
    private WorkItemEntity _root = null!;
    private WorkItemEntity _assigned = null!;
    private WorkItemEntity _secret = null!;
    private WorkItemEntity _below = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _postgres = new PostgreSqlBuilder().WithImage("postgres:17-alpine")
            .WithDatabase("tamma_test").WithUsername("tamma").WithPassword("tamma").Build();
        await _postgres.StartAsync();
        _org = new WorkItemVisibilityTests.Organization();
        var schema = TenantNaming.SchemaName(_org.Tenant);
        await new EfTenantDbMigrator().MigrateTenantAppAsync(
            new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString()) { SearchPath = schema }.ConnectionString);
        var factory = new DocumentTestData.SchemaRoutingFactory(_postgres.GetConnectionString()).Map(_org.Tenant, schema);
        _tenant = new DocumentTestData.FakeTenantContext(_org.Tenant);
        _projects = new ProjectRepository(factory, _tenant);
        _items = new WorkItemRepository(factory, _tenant);
        _iterations = new IterationRepository(factory, _tenant);
        _preferences = new TrackerPreferenceRepository(factory, _tenant);
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown() => await _postgres.DisposeAsync();

    /// <summary>
    /// RES (restricted repository): a root made by Creator, with a child assigned to Assignee and a
    /// secret child that has a child of its own, also assigned to Assignee. OPN has no repository,
    /// and UNK is linked to one nobody knows. Each of those has one item.
    /// </summary>
    [SetUp]
    public async Task SetUp()
    {
        foreach (var item in Enumerable.Reverse(await AllAsync())) await _items.DeleteAsync(item.Id);
        foreach (var project in await _projects.ListAsync(true))
        {
            foreach (var iteration in await _iterations.ListByProjectAsync(project.Id)) await _iterations.DeleteAsync(iteration.Id);
            await _projects.DeleteAsync(project.Id);
        }
        _restricted = await ProjectAsync("RES", _org.Repository);
        _open = await ProjectAsync("OPN", null);
        _unknown = await ProjectAsync("UNK", Guid.NewGuid());
        _iteration = await _iterations.CreateAsync(new IterationEntity { ProjectId = _restricted.Id, Name = "One", Status = "active" });
        _root = await ItemAsync(_restricted, "root", null, null);
        _assigned = await ItemAsync(_restricted, "assigned", _root.Id, _org.Assignee);
        _secret = await ItemAsync(_restricted, "secret", _root.Id, null);
        _below = await ItemAsync(_restricted, "below", _secret.Id, _org.Assignee);
        await ItemAsync(_open, "open", null, null);
        await ItemAsync(_unknown, "unknown", null, null);
    }

    private async Task<List<WorkItemEntity>> AllAsync()
    {
        var all = new List<WorkItemEntity>();
        foreach (var project in await _projects.ListAsync(true)) all.AddRange(await _items.ListAllForProjectAsync(project.Id));
        return all.OrderBy(i => i.CreatedAt).ToList();
    }

    private Task<ProjectEntity> ProjectAsync(string key, Guid? repository) =>
        _projects.CreateAsync(new ProjectEntity { Key = key, Name = key, EstimateScale = "fibonacci", RepositoryId = repository });

    private Task<WorkItemEntity> ItemAsync(ProjectEntity project, string title, Guid? parent, Guid? assignee) =>
        _items.CreateAsync(new WorkItemEntity
        {
            ProjectId = project.Id, Kind = "task", Status = "backlog", Title = title, ParentId = parent, Estimate = 1,
            IterationId = project == _restricted ? _iteration.Id : null, CreatedByUserId = _org.Creator, AssigneeUserId = assignee,
        });

    // A new one each time, as in a request.
    private WorkItemVisibility Visibility() => _org.Visibility(_projects, _tenant);
    private TrackerService Tracker() => new(_projects, _items, _preferences, Visibility(), _tenant);
    private BoardProjectionService Board() => new(_items, Visibility(), _tenant);
    private TrackerHierarchyService Hierarchy() => new(_items, Visibility(), _tenant);
    private IterationService Iterations() => new(_projects, _iterations, _items, Visibility(), _tenant);

    private Guid? Person(string who) => who == "engine" ? null : _org.Person(who);

    [TestCase("engine", "root,assigned,secret,below,open,unknown")]
    [TestCase("creator", "root,assigned,secret,below,open,unknown")]
    [TestCase("owner", "root,assigned,secret,below,open")]
    [TestCase("reader", "root,assigned,secret,below,open")]
    [TestCase("assignee", "assigned,below,open")]
    [TestCase("unrelated", "open")]
    public async Task Lists_and_boards_hold_what_the_person_may_see(string who, string titles)
    {
        var expected = titles.Split(',');
        var list = new List<string>();
        string? cursor = null;
        do
        {
            // One at a time: a hidden item must not leave a gap or an empty page.
            var page = await Tracker().ListWorkItemsAsync(new WorkItemListQuery { Limit = 1, Cursor = cursor }, Person(who));
            page.Items.Should().HaveCountLessThanOrEqualTo(1);
            list.AddRange(page.Items.Select(i => i.Title));
            cursor = page.NextCursor;
        }
        while (cursor is not null);
        list.Should().BeEquivalentTo(expected);

        var board = new List<string>();
        foreach (var project in new[] { _restricted, _open, _unknown })
        {
            var column = (await Board().GetBoardAsync(project.Id, Person(who), "status", null, null, null, null))
                .Columns.Single(c => c.Key == "backlog");
            column.TotalCount.Should().Be(column.Items.Count, "the total must not count hidden items");
            board.AddRange(column.Items.Select(i => i.Title));
        }
        board.Should().BeEquivalentTo(expected);

        foreach (var item in await AllAsync())
        {
            var sees = expected.Contains(item.Title);
            (await Tracker().GetWorkItemAsync(item.Id, Person(who)) is not null).Should().Be(sees, item.Title);
            (await Tracker().GetWorkItemByKeyAsync(item.Key, Person(who)) is not null).Should().Be(sees, item.Title);
            (await Tracker().GetWorkItemTimelineAsync(item.Id, Person(who), null, 50) is not null).Should().Be(sees, item.Title);
            ((await Hierarchy().GetSubtreeAsync(item.Id, Person(who))).Count > 0).Should().Be(sees, item.Title);
        }
    }

    [TestCase("unrelated", "root")]
    [TestCase("assignee", "root,assigned")]
    [TestCase("reader", "root,assigned,secret,below")]
    [TestCase("engine", "root,assigned,secret,below")]
    public async Task Subtrees_and_child_counts_leave_hidden_items_out(string who, string titles)
    {
        // Everyone here may open the root; only the items below it differ.
        var viewer = Person(who);
        if (viewer is Guid person)
        {
            _root.CreatedByUserId = person;
            await SetCreatorAsync(_root.Id, person);
        }
        var expected = titles.Split(',');
        var children = expected.Count(t => t is "assigned" or "secret");

        var subtree = await Hierarchy().GetSubtreeAsync(_root.Id, viewer);
        subtree.Select(n => n.Item.Title).Should().BeEquivalentTo(expected, "a hidden item takes everything below it along");
        subtree[0].ChildCount.Should().Be(children);
        subtree[0].ChildCountByStatus.Values.Sum().Should().Be(children);

        var list = await Tracker().ListWorkItemsAsync(new WorkItemListQuery { ProjectId = _restricted.Id }, viewer);
        list.Rollups![_root.Id].ChildCount.Should().Be(children);
        var card = (await Board().GetBoardAsync(_restricted.Id, viewer, "status", null, null, null, null))
            .Columns.SelectMany(c => c.Items).Single(i => i.Id == _root.Id);
        card.ChildCount.Should().Be(children);
        (await Tracker().ChildrenAsync(_root.Id, viewer, 50)).Should().HaveCount(children);
    }

    [TestCase("engine", 4)]
    [TestCase("reader", 4)]
    [TestCase("assignee", 2)]
    [TestCase("unrelated", 0)]
    public async Task Iteration_totals_do_not_count_hidden_items(string who, int seen)
    {
        var summary = (await Iterations().GetSummaryAsync(_iteration.Id, Person(who)))!;
        summary.CommittedCount.Should().Be(seen);
        summary.TotalEstimate.Should().Be(seen);
        (await Tracker().ProjectWorkItemsAsync(_restricted.Id, Person(who), 50)).Should().HaveCount(seen);

        var closed = (await Iterations().PatchAsync(
            _iteration.Id, Person(who), new PatchIterationRequest { Status = Optional<string>.Set("closed") }, null))!;
        closed.MovedCount.Should().Be(seen);
        closed.LeftCount.Should().Be(0);
        (await _items.ListAllForProjectAsync(_restricted.Id)).Should().OnlyContain(i => i.IterationId == null, "every open item is carried over");
    }

    private async Task SetCreatorAsync(Guid id, Guid creator)
    {
        await using var db = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString())
        {
            SearchPath = TenantNaming.SchemaName(_org.Tenant),
        }.ConnectionString);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand("""UPDATE work_items SET "CreatedByUserId" = @creator WHERE "Id" = @id""", db);
        command.Parameters.AddWithValue("creator", creator);
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync();
    }
}
