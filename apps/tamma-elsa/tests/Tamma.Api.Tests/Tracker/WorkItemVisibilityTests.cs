using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Moq;
using NUnit.Framework;
using Tamma.Api.Dtos.Tracker;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Tracker;
using Tamma.Core;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Tracker;

/// <summary>
/// Who may see a work item, decided by the real <see cref="TaskAudienceResolver"/> over a made-up
/// organization. No Docker: the repositories are mocks. <c>WorkItemVisibilityPostgresTests</c>
/// covers the same people against the real queries.
/// </summary>
[TestFixture]
public class WorkItemVisibilityTests
{
    /// <summary>No per-person rule, for tests about something else.</summary>
    internal static WorkItemVisibility Unlimited(IProjectRepository projects, ITenantContext tenant) =>
        new(projects, new InitiatorOnlyTaskAudienceResolver(), new UserRepoScopeCache(TimeProvider.System), tenant);

    /// <summary>An organization with a restricted repository that only <see cref="Reader"/> was given.</summary>
    internal sealed class Organization
    {
        public Guid Tenant { get; init; } = Guid.NewGuid();
        public Guid Owner { get; } = Guid.NewGuid();
        public Guid Admin { get; } = Guid.NewGuid();
        public Guid Reader { get; } = Guid.NewGuid();
        public Guid Creator { get; } = Guid.NewGuid();
        public Guid Assignee { get; } = Guid.NewGuid();
        public Guid Unrelated { get; } = Guid.NewGuid();
        public Guid Repository { get; } = Guid.NewGuid();
        public Mock<IRepoAccessRepository> Repositories { get; } = new();
        public Mock<ITenantMembershipRepository> Members { get; } = new();
        public Mock<ITenantContext> TenantContext { get; } = new();
        /// <summary>Shared by all requests, as in the running API.</summary>
        public UserRepoScopeCache Scopes { get; } = new(TimeProvider.System);
        public bool Unregistered { get; set; }

        public Organization()
        {
            TenantContext.SetupGet(t => t.TenantId).Returns(() => Tenant);
            List<RegisteredRepo> Catalogue() => Unregistered ? [] :
                [new() { Id = Repository, TenantId = Tenant, RepoFullName = "acme/private", Visibility = "restricted" }];
            Repositories.Setup(r => r.GetUserRepoScopeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid _, Guid user, CancellationToken _) => new UserRepoScopeSnapshotData(
                    Catalogue(), user == Reader ? [new RepoGrantEntry(Repository, "read")] : []));
            Repositories.Setup(r => r.GetRepoByIdAsync(Tenant, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid _, Guid id, CancellationToken _) => Catalogue().SingleOrDefault(r => r.Id == id));
            Repositories.Setup(r => r.GetRepoAudienceAsync(Tenant, Repository, It.IsAny<CancellationToken>()))
                .ReturnsAsync([new UserGrantEntry(Reader, "read")]);
            Members.Setup(m => m.GetRoleAsync(It.IsAny<Guid>(), It.IsAny<Guid>())).ReturnsAsync((Guid _, Guid user) => Role(user));
            Guid[] people = [Owner, Admin, Reader, Creator, Assignee, Unrelated];
            Members.Setup(m => m.ListAllByTenantAsync(It.IsAny<Guid>())).ReturnsAsync(() =>
                people.Select(p => new TenantMembership { TenantId = Tenant, UserId = p, Role = Role(p) }).ToList());
            Members.Setup(m => m.ListMemberNamesAsync(It.IsAny<Guid>())).ReturnsAsync(() =>
                people.ToDictionary(p => p, p => new MemberName(p == Reader || p == Unrelated ? "Alex Example" : null, $"login-{Array.IndexOf(people, p)}")));
        }

        private string Role(Guid user) => user == Owner ? "owner" : user == Admin ? "admin" : "member";

        public WorkItemVisibility Visibility(IProjectRepository projects, ITenantContext? tenant = null)
        {
            return new WorkItemVisibility(projects, Audience(), Scopes, tenant ?? TenantContext.Object);
        }

        public TaskAudienceResolver Audience() => new(Repositories.Object, Members.Object, Scopes);

        public Guid Person(string who) => who switch
        {
            "owner" => Owner, "admin" => Admin, "reader" => Reader, "creator" => Creator, "assignee" => Assignee, _ => Unrelated,
        };
    }

    private Organization _org = null!;
    private Mock<IProjectRepository> _projects = null!;
    private Mock<IWorkItemRepository> _items = null!;
    private ProjectEntity _project = null!;
    private WorkItemEntity _item = null!;

    [SetUp]
    public void SetUp()
    {
        _org = new Organization();
        _project = new ProjectEntity { Id = Guid.NewGuid(), Key = "TAM", Name = "Tam", EstimateScale = "not_used", RepositoryId = _org.Repository };
        _item = Item("TAM-1", _org.Creator, _org.Assignee);
        _projects = new Mock<IProjectRepository>();
        _projects.Setup(p => p.GetAsync(_project.Id)).ReturnsAsync(() => _project);
        _projects.Setup(p => p.ListAsync(true)).ReturnsAsync(() => [_project]);
        _items = new Mock<IWorkItemRepository>();
        Store(_item);
        _items.Setup(r => r.GetTimelineAsync(It.IsAny<string>(), null, 50, It.IsAny<IReadOnlyList<string>>()))
            .ReturnsAsync((Array.Empty<DomainEvent>(), false));
        _items.Setup(r => r.ListAsync(It.IsAny<WorkItemQuery>())).ReturnsAsync([]);
        _items.Setup(r => r.DeleteAsync(It.IsAny<Guid>(), It.IsAny<int?>(), It.IsAny<Func<TenantDbContext, Task>>())).ReturnsAsync(true);
    }

    private WorkItemEntity Item(string key, Guid createdBy, Guid? assignee = null) => new()
    {
        Id = Guid.NewGuid(), ProjectId = _project.Id, Key = key, Kind = "task", Status = "backlog", Title = $"Secret {key}",
        Rank = "a", SiblingRank = "a", Version = 3, CreatedByUserId = createdBy, AssigneeUserId = assignee,
    };

    private void Store(WorkItemEntity item)
    {
        _items.Setup(r => r.GetAsync(item.Id)).ReturnsAsync(item);
        _items.Setup(r => r.GetByKeyAsync(item.Key)).ReturnsAsync(item);
        _items.Setup(r => r.UpdateAsync(item, It.IsAny<int?>(), It.IsAny<Func<TenantDbContext, Task>>())).ReturnsAsync(item);
        _items.Setup(r => r.SetStatusAsync(item.Id, It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<Func<TenantDbContext, Task>>())).ReturnsAsync(item);
        _items.Setup(r => r.SetRanksAsync(item.Id, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>())).ReturnsAsync(item);
        _items.Setup(r => r.ReparentTransactionalAsync(item.Id, It.IsAny<Guid?>(), It.IsAny<int?>())).ReturnsAsync(item);
    }

    private TrackerService Tracker() => new(
        _projects.Object, _items.Object, Mock.Of<ITrackerPreferenceRepository>(), _org.Visibility(_projects.Object), _org.TenantContext.Object);

    private TrackerHierarchyService Hierarchy() => new(_items.Object, _org.Visibility(_projects.Object), _org.TenantContext.Object);

    private static DefaultHttpContext As(Guid user, string? ifMatch = null)
    {
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", user.ToString())], "test")) };
        if (ifMatch is not null) http.Request.Headers.IfMatch = ifMatch;
        return http;
    }

    private static T Body<T>(string json) => JsonSerializer.Deserialize<T>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    private static (int? Status, string Body) Answer(IResult result) =>
        (((IStatusCodeHttpResult)result).StatusCode, JsonSerializer.Serialize((result as IValueHttpResult)?.Value));

    /// <summary>Every read and write by id or key, through the endpoints.</summary>
    private IEnumerable<(string Name, Func<Guid, string, HttpContext, Task<IResult>> Call)> Calls()
    {
        yield return ("by id", (id, _, http) => TrackerEndpoints.GetWorkItem(id, Tracker(), http));
        yield return ("by key", (_, key, http) => TrackerEndpoints.GetWorkItemByKey(key, Tracker(), http));
        yield return ("timeline", (id, _, http) => TrackerEndpoints.GetTimeline(id, null, null, Tracker(), http.User));
        yield return ("patch", (id, _, http) => TrackerEndpoints.PatchWorkItem(id, Body<PatchWorkItemRequest>("""{"title":"new"}"""), Tracker(), http));
        yield return ("status", (id, _, http) => TrackerEndpoints.SetWorkItemStatus(id, Body<SetStatusRequest>("""{"status":"done"}"""), Tracker(), http));
        yield return ("move", (id, _, http) => TrackerEndpoints.MoveWorkItem(id, null, Hierarchy(), http));
        yield return ("parent", (id, _, http) => TrackerEndpoints.SetParent(id, Body<SetParentRequest>("""{"parentId":null}"""), Hierarchy(), http));
        yield return ("delete", (id, _, http) => TrackerEndpoints.DeleteWorkItem(id, Tracker(), http));
        // Last: it takes the item away from its assignee.
        yield return ("assign", (id, _, http) => TrackerEndpoints.AssignWorkItem(id, Body<AssignRequest>("""{"assigneeUserId":null}"""), Tracker(), http));
    }

    [Test]
    public async Task TheTimeline_HasTheSavedReason_ForWhoeverMaySeeTheItem()
    {
        DomainEvent Decision(string data) => new() { Id = Guid.NewGuid(), Type = "APPROVAL.PROVIDED", Data = data };
        _items.Setup(r => r.GetTimelineAsync(It.IsAny<string>(), null, 50, It.IsAny<IReadOnlyList<string>>())).ReturnsAsync((new[]
        {
            Decision("""{"decisionId":"d-1","transcript":"s-1"}"""), Decision("""{"decisionId":"d-1"}"""), Decision("""{"transcript":"s-2"}"""),
            Decision("""{"note":"by a person"}"""),
        }, false));
        var outbox = new Mock<IChannelOutboxRepository>();
        outbox.Setup(o => o.GetDecisionReasonsAsync(_org.TenantContext.Object.TenantId!.Value, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string> { ["d-1"] = "The plan covers it." });
        Task<IResult> As(Guid person) => TrackerEndpoints.GetTimeline(
            _item.Id, null, null, Tracker(), WorkItemVisibilityTests.As(person).User, outbox.Object, _org.TenantContext.Object);

        using var body = JsonDocument.Parse(Answer(await As(_org.Creator)).Body);
        body.RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("orchestratorReason").GetString())
            .Should().Equal("The plan covers it.", null, "No reason was saved for this decision.", null);

        Answer(await As(_org.Unrelated)).Status.Should().Be(404);
        outbox.Verify(o => o.GetDecisionReasonsAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private async Task ExpectAsync(Guid person, bool sees, bool checkFails = false)
    {
        foreach (var (name, call) in Calls())
        {
            var (status, body) = Answer(await call(_item.Id, _item.Key, As(person)));
            if (sees)
            {
                status.Should().BeOneOf([200, 204], name);
                continue;
            }
            if (checkFails && name == "assign")
            {
                status.Should().Be(503, name);
                continue;
            }
            status.Should().Be(404, name);
            // Word for word the answer for an item that does not exist, even with an outdated version.
            var missing = Guid.NewGuid();
            Answer(await call(_item.Id, _item.Key, As(person, ifMatch: "1"))).Body.Should().Be(body, name);
            Answer(await call(missing, "TAM-999", As(person, ifMatch: "1"))).Body
                .Replace(missing.ToString(), _item.Id.ToString()).Replace("TAM-999", _item.Key).Should().Be(body, name);
        }
    }

    [TestCase("owner", true)]
    [TestCase("admin", true)]
    [TestCase("reader", true)]
    [TestCase("creator", true)]
    [TestCase("assignee", true)]
    [TestCase("unrelated", false)]
    public Task An_item_of_a_restricted_repository_follows_repository_access(string who, bool sees) =>
        ExpectAsync(_org.Person(who), sees);

    [TestCase("owner")]
    [TestCase("reader")]
    [TestCase("unrelated")]
    public async Task An_item_of_a_project_without_a_repository_is_open_to_the_organization(string who)
    {
        _project.RepositoryId = null;
        await ExpectAsync(_org.Person(who), sees: true);
    }

    [TestCase("creator", true)]
    [TestCase("assignee", true)]
    [TestCase("reader", false)]
    [TestCase("owner", false)]
    public async Task An_unknown_repository_hides_the_item_from_all_but_its_creator_and_assignee(string who, bool sees)
    {
        _project.RepositoryId = Guid.NewGuid();
        await ExpectAsync(_org.Person(who), sees);
    }

    [TestCase("creator", true)]
    [TestCase("assignee", true)]
    [TestCase("reader", false)]
    [TestCase("owner", false)]
    public async Task A_failing_access_check_hides_the_item_from_all_but_its_creator_and_assignee(string who, bool sees)
    {
        _org.Repositories.Setup(r => r.GetUserRepoScopeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database unavailable"));
        await ExpectAsync(_org.Person(who), sees, checkFails: true);
    }

    [Test]
    public async Task A_repository_registered_after_the_access_copy_was_made_is_not_open()
    {
        // Another API process registered the restricted repository; this one still has the older copy.
        _org.Unregistered = true;
        _project.RepositoryId = null;
        (await Tracker().GetWorkItemAsync(_item.Id, _org.Unrelated)).Should().NotBeNull("this fills the copy");
        (await Tracker().GetWorkItemAsync(_item.Id, _org.Reader)).Should().NotBeNull();
        _org.Unregistered = false;
        _project.RepositoryId = _org.Repository;

        await ExpectAsync(_org.Unrelated, sees: false);
        (await Tracker().GetWorkItemAsync(_item.Id, _org.Reader)).Should().NotBeNull("the copy is refreshed, not just refused");
    }

    [Test]
    public async Task A_failed_check_is_not_repeated_for_every_project()
    {
        _projects.Setup(p => p.ListAsync(true)).ReturnsAsync(
            [_project, new ProjectEntity { Id = Guid.NewGuid(), Key = "TWO", Name = "Two", RepositoryId = _org.Repository }]);
        _org.Repositories.Setup(r => r.GetUserRepoScopeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database unavailable"));
        (await _org.Visibility(_projects.Object).ForAsync(_org.Owner, null))!.ProjectIds.Should().BeEmpty();
        _org.Repositories.Verify(r => r.GetUserRepoScopeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);

        _projects.Setup(p => p.ListAsync(true)).ThrowsAsync(new InvalidOperationException("database unavailable"));
        (await _org.Visibility(_projects.Object).ForAsync(_org.Owner, null))!.ProjectIds.Should().BeEmpty();
    }

    // ── who may be given an item ──

    /// <summary>The status and error code of each write that can set an assignee.</summary>
    private async Task<List<(int? Status, string Body)>> AssignEveryWayAsync(Guid person, bool create = true)
    {
        // The creator always sees the item; an owner can create in any project.
        var creator = As(_org.Creator);
        var owner = As(_org.Owner);
        _items.Setup(r => r.CreateAsync(It.IsAny<WorkItemEntity>())).ReturnsAsync((WorkItemEntity i) => i);
        var answers = new List<(int? Status, string Body)>();
        foreach (var call in new Func<Task<IResult>>[]
                 {
                     () => TrackerEndpoints.AssignWorkItem(_item.Id, Body<AssignRequest>($$"""{"assigneeUserId":"{{person}}"}"""), Tracker(), creator),
                     () => TrackerEndpoints.PatchWorkItem(_item.Id, Body<PatchWorkItemRequest>($$"""{"assigneeUserId":"{{person}}"}"""), Tracker(), creator),
                     () => TrackerEndpoints.CreateWorkItem(Body<CreateWorkItemRequest>(
                         $$"""{"projectId":"{{_project.Id}}","title":"t","kind":"task","assigneeUserId":"{{person}}"}"""), Tracker(), owner.User, owner),
                 }.Take(create ? 3 : 2))
        {
            _item.AssigneeUserId = _org.Assignee;
            answers.Add(Answer(await call()));
        }
        return answers;
    }

    private async Task ExpectAssignAsync(Guid person, bool allowed)
    {
        var answers = await AssignEveryWayAsync(person);
        if (allowed)
        {
            answers.Select(a => a.Status).Should().Equal(200, 200, 201);
            return;
        }
        answers.Should().OnlyContain(a => a.Status == 400 && a.Body.Contains("TRACKER.ASSIGNEE_NOT_ALLOWED"));
        _items.Verify(r => r.UpdateAsync(It.IsAny<WorkItemEntity>(), It.IsAny<int?>(), It.IsAny<Func<TenantDbContext, Task>>()), Times.Never);
        _items.Verify(r => r.CreateAsync(It.IsAny<WorkItemEntity>()), Times.Never);
    }

    private async Task<Dictionary<Guid, AssignableMemberResponse>> PickerAsync() =>
        ((AssignableResponse)((IValueHttpResult)await ListAsync(_org.Creator)).Value!).Members.ToDictionary(m => m.UserId);

    private Task<IResult> ListAsync(Guid person) => TrackerEndpoints.ListAssignable(
        _item.Id, new TrackerAssigneeResolver(_org.Audience(), _org.Members.Object, _org.Visibility(_projects.Object)),
        Tracker(), As(person).User, _org.TenantContext.Object);

    [TestCase("owner", true)]
    [TestCase("admin", true)]
    [TestCase("reader", true)]
    [TestCase("creator", false)]
    [TestCase("unrelated", false)]
    public async Task Only_someone_who_can_read_the_repository_can_be_assigned(string who, bool allowed)
    {
        await ExpectAssignAsync(_org.Person(who), allowed);
        (await PickerAsync()).ContainsKey(_org.Person(who)).Should().Be(allowed, "the picker offers who the API takes");
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task An_id_that_is_not_a_member_is_refused(bool hasRepository)
    {
        if (!hasRepository) _project.RepositoryId = null;
        await ExpectAssignAsync(Guid.NewGuid(), allowed: false);
    }

    [Test]
    public async Task Any_member_can_be_assigned_in_a_project_without_a_repository()
    {
        _project.RepositoryId = null;
        await ExpectAssignAsync(_org.Unrelated, allowed: true);
        (await PickerAsync()).Values.Should().HaveCount(6).And.OnlyContain(m => m.CanBeAssigned);
    }

    [Test]
    public async Task Nobody_can_be_assigned_when_the_repository_is_unknown()
    {
        _project.RepositoryId = Guid.NewGuid();
        await ExpectAssignAsync(_org.Owner, allowed: false);
        (await AssignEveryWayAsync(_org.Owner)).Should().OnlyContain(a => a.Body.Contains("not registered"));
        (await PickerAsync()).Keys.Should().Equal([_org.Assignee], "only the current assignee is shown");
        Answer(await ListAsync(_org.Creator)).Body.Should().Contain("\"repositoryNotRegistered\":true");
    }

    [Test]
    public async Task A_current_assignee_without_access_stays_and_is_marked()
    {
        var picker = await PickerAsync();
        picker.Keys.Should().BeEquivalentTo([_org.Owner, _org.Admin, _org.Reader, _org.Assignee]);
        picker[_org.Assignee].CanBeAssigned.Should().BeFalse();
        picker[_org.Reader].CanBeAssigned.Should().BeTrue();
        picker[_org.Reader].Name.Should().Be("Alex Example (login-2)", "the same name as in the organization's list");

        (await TrackerAnswer($$"""{"title":"new","assigneeUserId":"{{_org.Assignee}}"}""")).Should().Be(200, "the assignee does not change");
        (await TrackerAnswer("""{"assigneeUserId":null}""")).Should().Be(200);

        async Task<int?> TrackerAnswer(string patch) =>
            Answer(await TrackerEndpoints.PatchWorkItem(_item.Id, Body<PatchWorkItemRequest>(patch), Tracker(), As(_org.Creator))).Status;
    }

    [Test]
    public async Task An_older_copy_of_someones_access_does_not_make_an_unregistered_repository_open()
    {
        // The owner's saved access still holds the repository; it was removed from the organization since.
        (await _org.Visibility(_projects.Object).ForAsync(_org.Owner, _project.Id))!.ProjectIds.Should().NotBeEmpty("this fills the copy");
        _org.Unregistered = true;
        await ExpectAssignAsync(_org.Unrelated, allowed: false);
        await ExpectAssignAsync(_org.Owner, allowed: false);
    }

    private static readonly Exception Down = new InvalidOperationException("database unavailable");

    [TestCase("members")]
    [TestCase("repository")]
    [TestCase("grants")]
    [TestCase("project")]
    public async Task When_a_lookup_fails_nobody_is_assigned_and_the_answer_says_so(string lookup)
    {
        FailLookup(lookup, Down);

        Answer(await ListAsync(_org.Creator)).Should().Match<(int? Status, string Body)>(a => a.Status == 503 && a.Body.Contains("TRACKER.ACCESS_CHECK_FAILED"));
        // Creating reads the project itself first, before anything about access.
        foreach (var (status, body) in (await AssignEveryWayAsync(_org.Reader, create: lookup != "project")))
        {
            status.Should().Be(503);
            body.Should().Contain("TRACKER.ACCESS_CHECK_FAILED").And.NotContain("database unavailable");
        }
        _items.Verify(r => r.UpdateAsync(It.IsAny<WorkItemEntity>(), It.IsAny<int?>(), It.IsAny<Func<TenantDbContext, Task>>()), Times.Never);
        _items.Verify(r => r.CreateAsync(It.IsAny<WorkItemEntity>()), Times.Never);
    }

    [TestCase("members")]
    [TestCase("repository")]
    [TestCase("grants")]
    [TestCase("names")]
    public async Task A_cancelled_lookup_stays_cancelled(string lookup)
    {
        FailLookup(lookup, new OperationCanceledException());
        await FluentActions.Awaiting(() => ListAsync(_org.Creator)).Should().ThrowAsync<OperationCanceledException>();
    }

    private void FailLookup(string lookup, Exception error)
    {
        switch (lookup)
        {
            case "members": _org.Members.Setup(m => m.ListAllByTenantAsync(It.IsAny<Guid>())).ThrowsAsync(error); break;
            case "names": _org.Members.Setup(m => m.ListMemberNamesAsync(It.IsAny<Guid>())).ThrowsAsync(error); break;
            case "project": _projects.Setup(p => p.GetAsync(It.IsAny<Guid>())).ThrowsAsync(error); break;
            case "repository":
                _org.Repositories.Setup(r => r.GetRepoByIdAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ThrowsAsync(error);
                break;
            default:
                _org.Repositories.Setup(r => r.GetRepoAudienceAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ThrowsAsync(error);
                break;
        }
    }

    [Test]
    public async Task When_the_callers_own_access_cannot_be_checked_the_item_is_not_reported_as_missing()
    {
        _org.Repositories.Setup(r => r.GetUserRepoScopeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ThrowsAsync(Down);
        var body = $$"""{"assigneeUserId":"{{_org.Reader}}"}""";

        Answer(await ListAsync(_org.Owner)).Status.Should().Be(503);
        Answer(await TrackerEndpoints.AssignWorkItem(_item.Id, Body<AssignRequest>(body), Tracker(), As(_org.Owner))).Status.Should().Be(503);
        Answer(await TrackerEndpoints.PatchWorkItem(_item.Id, Body<PatchWorkItemRequest>(body), Tracker(), As(_org.Owner))).Status.Should().Be(503);
        Answer(await TrackerEndpoints.CreateWorkItem(Body<CreateWorkItemRequest>(
            $$"""{"projectId":"{{_project.Id}}","title":"t","kind":"task","parentId":"{{_item.Id}}","assigneeUserId":"{{_org.Reader}}"}"""),
            Tracker(), As(_org.Owner).User, As(_org.Owner))).Status.Should().Be(503);
    }

    [Test]
    public async Task When_only_the_names_cannot_be_read_the_people_are_still_listed()
    {
        FailLookup("names", Down);
        var picker = await PickerAsync();
        picker.Keys.Should().BeEquivalentTo([_org.Owner, _org.Admin, _org.Reader, _org.Assignee]);
        picker[_org.Reader].Name.Should().Be($"Name not available ({_org.Reader.ToString("N")[^8..]})", "people can still be told apart");
    }

    [Test]
    public async Task The_people_for_a_hidden_item_are_not_listed() =>
        Answer(await ListAsync(_org.Unrelated)).Status.Should().Be(404);

    [Test]
    public async Task Without_if_match_only_the_version_that_was_read_is_written_back()
    {
        await TrackerEndpoints.PatchWorkItem(_item.Id, Body<PatchWorkItemRequest>("""{"title":"new"}"""), Tracker(), As(_org.Creator));
        await TrackerEndpoints.AssignWorkItem(_item.Id, Body<AssignRequest>("""{"assigneeUserId":null}"""), Tracker(), As(_org.Creator));
        _items.Verify(r => r.UpdateAsync(_item, 3, It.IsAny<Func<TenantDbContext, Task>>()), Times.Exactly(2));
        _items.Verify(r => r.UpdateAsync(It.IsAny<WorkItemEntity>(), It.IsAny<int?>(), It.IsAny<Func<TenantDbContext, Task>>()), Times.Exactly(2));
    }

    [TestCase("service", true)]
    [TestCase("installation", false)]
    public async Task Creating_under_a_parent_uses_the_same_identity_as_reading_it(string scope, bool allowed)
    {
        // An installation key's owner can be a plain number; a service key's name can look like an id.
        var owner = scope == "service" ? Guid.NewGuid().ToString() : "12345";
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, owner), new Claim("scope", scope)], "ApiKey")),
        };
        _items.Setup(r => r.CreateAsync(It.IsAny<WorkItemEntity>())).ReturnsAsync((WorkItemEntity i) => i);
        var result = await TrackerEndpoints.CreateWorkItem(
            Body<CreateWorkItemRequest>($$"""{"projectId":"{{_project.Id}}","title":"t","kind":"task","parentId":"{{_item.Id}}"}"""),
            Tracker(), http.User, http);
        Answer(result).Status.Should().Be(allowed ? 201 : 404);
    }

    [Test]
    public async Task The_engine_sees_everything()
    {
        _project.RepositoryId = Guid.NewGuid();
        (await Tracker().GetWorkItemAsync(_item.Id, null)).Should().NotBeNull();
        (await _org.Visibility(_projects.Object).ForAsync(null, null)).Should().BeNull("no filter reaches the queries");
    }

    [TestCase("service", 200)]
    [TestCase("user", 404)]
    [TestCase(null, 404)]
    public async Task Only_a_service_key_is_the_engine(string? scope, int status)
    {
        // Neither has a readable person id; that alone must not open every item.
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "tamma-engine") };
        if (scope is not null) claims.Add(new Claim("scope", scope));
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "ApiKey")) };
        foreach (var (name, call) in Calls().Take(4))
            Answer(await call(_item.Id, _item.Key, http)).Status.Should().Be(status, name);
    }

    [Test]
    public async Task Repositories_are_looked_up_once_per_request_and_not_per_item()
    {
        var visibility = _org.Visibility(_projects.Object);
        for (var i = 0; i < 20; i++)
            (await visibility.CanSeeAsync(Item($"TAM-{i}", _org.Creator), _org.Reader)).Should().BeTrue();
        await visibility.ForAsync(_org.Reader, null);

        _projects.Verify(p => p.GetAsync(It.IsAny<Guid>()), Times.Once);
        _org.Repositories.Verify(r => r.GetUserRepoScopeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task A_hidden_parent_or_neighbour_is_refused_like_a_missing_one()
    {
        var person = _org.Assignee; // sees _item, not the other one
        var hidden = Item("TAM-2", _org.Creator);
        Store(hidden);
        async Task<string> Error(Func<Guid, Task> act, Guid id)
        {
            var error = (await FluentActions.Awaiting(() => act(id)).Should().ThrowAsync<TammaError>()).Which;
            return $"{error.Code} {error.Message}".Replace(id.ToString(), "ID");
        }
        foreach (var act in new Func<Guid, Task>[]
                 {
                     id => Hierarchy().ReparentAsync(_item.Id, person, id, ifMatchVersion: 1),
                     id => Hierarchy().MoveAsync(_item.Id, person, id, null, null),
                     id => Hierarchy().MoveAsync(_item.Id, person, null, id, null),
                     id => Tracker().CreateWorkItemAsync(
                         Body<CreateWorkItemRequest>($$"""{"projectId":"{{_project.Id}}","title":"t","kind":"task","parentId":"{{id}}"}"""), person, person),
                 })
        {
            (await Error(act, hidden.Id)).Should().Be(await Error(act, Guid.NewGuid()));
        }
    }

    [Test]
    public async Task A_refused_kind_change_does_not_name_or_count_hidden_items()
    {
        var hiddenParent = Item("TAM-2", _org.Creator);
        Store(hiddenParent);
        _item.ParentId = hiddenParent.Id;
        Func<Task> change = () => Tracker().PatchWorkItemAsync(_item.Id, _org.Assignee, Body<PatchWorkItemRequest>("""{"kind":"epic"}"""), null);

        var error = (await change.Should().ThrowAsync<TammaError>()).Which;
        error.Code.Should().Be("KIND_NOT_PERMITTED");
        (error.Message + JsonSerializer.Serialize(error.Context)).Should().NotContain("TAM-2").And.NotContain(hiddenParent.Id.ToString()).And.NotContain("0 hier");
    }

    [Test]
    public async Task Committing_a_hidden_item_reports_it_as_missing()
    {
        var iteration = new IterationEntity { Id = Guid.NewGuid(), ProjectId = _project.Id, Name = "One", Status = "planned" };
        _item.IterationId = iteration.Id;
        var iterations = new Mock<IIterationRepository>();
        iterations.Setup(i => i.GetAsync(iteration.Id)).ReturnsAsync(iteration);
        _items.Setup(r => r.GetByIdsAsync(It.IsAny<IReadOnlyCollection<Guid>>())).ReturnsAsync([_item]);
        var service = new IterationService(
            _projects.Object, iterations.Object, _items.Object, _org.Visibility(_projects.Object), _org.TenantContext.Object);

        var commit = () => service.CommitItemsAsync(iteration.Id, _org.Unrelated, [_item.Id]);
        (await commit.Should().ThrowAsync<TammaError>()).Which.Code.Should().Be("TRACKER.NOT_FOUND");
        (await service.UncommitItemAsync(iteration.Id, _org.Unrelated, _item.Id)).Should().BeFalse();
        _items.Verify(r => r.BulkSetIterationAsync(
            It.IsAny<Guid>(), It.IsAny<IReadOnlyList<Guid>>(), It.IsAny<Guid?>(), It.IsAny<Func<TenantDbContext, Task>>()), Times.Never);
        (await service.CommitItemsAsync(iteration.Id, _org.Reader, [_item.Id])).CommittedCount.Should().Be(1);
    }

    [Test]
    public async Task The_engine_reads_an_iteration_summary_without_a_lookup()
    {
        // Strict: any call but the summary itself fails.
        var iteration = new IterationEntity { Id = Guid.NewGuid(), ProjectId = _project.Id, Name = "One", Status = "active" };
        var iterations = new Mock<IIterationRepository>(MockBehavior.Strict);
        iterations.Setup(i => i.GetSummaryAsync(iteration.Id, null)).ReturnsAsync(new IterationSummaryData(iteration, "not_used", []));
        var service = new IterationService(
            _projects.Object, iterations.Object, _items.Object, _org.Visibility(_projects.Object), _org.TenantContext.Object);

        (await service.GetSummaryAsync(iteration.Id, null)).Should().NotBeNull();
        _projects.VerifyNoOtherCalls();
    }
}
