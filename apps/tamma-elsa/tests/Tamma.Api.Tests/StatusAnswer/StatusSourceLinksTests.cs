using System.Security.Claims;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Endpoints;
using Tamma.Api.Services;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Orchestrator;
using Tamma.Api.Services.StatusAnswer;
using Tamma.Api.Services.Tracker;
using Tamma.Core.StatusAnswer;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Tamma.Platforms.Abstractions;

namespace Tamma.Api.Tests.StatusAnswer;

/// <summary>
/// Issue #779: every source link in a status answer opens a dashboard page a plain member can open,
/// and that page shows a person nothing the answer itself would have left out for them.
/// </summary>
[TestFixture]
public sealed class StatusSourceLinksTests
{
    private const string Dashboard = "https://dash.example";
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly Guid OtherUser = Guid.NewGuid();

    private Mock<IEventRepository> _events = null!;
    private Mock<IElsaWorkflowService> _elsa = null!;
    private Mock<IDocumentInstanceRepository> _documents = null!;
    private Mock<ITrackerService> _tracker = null!;
    private Mock<ITaskAudienceResolver> _audience = null!;
    private List<DomainEvent> _rows = null!;

    [SetUp]
    public void SetUp()
    {
        _rows = new List<DomainEvent>();
        _events = new Mock<IEventRepository>();
        _events.Setup(e => e.GetByIdAsync(It.IsAny<Guid>())).ReturnsAsync((Guid id) => _rows.FirstOrDefault(r => r.Id == id));
        _events.Setup(e => e.QueryRecentExcludingTypePrefixesAsync(TenantId, It.IsAny<IReadOnlyList<string>>(), It.IsAny<int>()))
            .ReturnsAsync(() => _rows.ToList());
        _events.Setup(e => e.QueryAsync(It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<int>()))
            .ReturnsAsync(new List<DomainEvent>());
        _events.Setup(e => e.QueryEventsAsync(
                TenantId, It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<DateTimeOffset?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<bool>()))
            .ReturnsAsync((Guid _, string? type, bool _, string? correlationId, string? _, DateTimeOffset? _,
                DateTimeOffset? _, long? _, int _, bool _) =>
                ((IReadOnlyList<DomainEvent>)_rows.Where(r => (type is null || r.Type == type)
                    && (correlationId is null || r.Tags.Contains($"\"correlationId\":\"{correlationId}\""))).ToList(), (int?)null));
        _elsa = new Mock<IElsaWorkflowService>();
        _elsa.Setup(e => e.GetWorkflowStatusAsync(It.IsAny<string>()))
            .ReturnsAsync((string id) => new WorkflowStatus { InstanceId = id, WorkflowName = "single-issue-cycle", Status = "Running" });
        _documents = new Mock<IDocumentInstanceRepository>();
        _tracker = new Mock<ITrackerService>();
        _audience = new Mock<ITaskAudienceResolver>();
        _audience.Setup(a => a.CanSeeAsync(UserId, It.IsAny<TaskRef>())).ReturnsAsync((Guid _, TaskRef t) => t.RepoKey is null or "acme/shop");
        _audience.Setup(a => a.EligibleAudienceAsync(It.IsAny<TaskRef>(), It.IsAny<string>())).ReturnsAsync(Array.Empty<AudienceMember>());
    }

    private LiveStatusAnswerSourceGatherer Gatherer()
    {
        var access = new Mock<IRepoAccessEvaluator>();
        access.Setup(a => a.GetEffectiveAccessLevelAsync(UserId, TenantId, null, "acme/shop", It.IsAny<CancellationToken>())).ReturnsAsync("view");
        return new LiveStatusAnswerSourceGatherer(
            _events.Object, _elsa.Object, _documents.Object, new Mock<IPlatformResolver>().Object,
            NullLogger<LiveStatusAnswerSourceGatherer>.Instance, repoAccess: access.Object, audience: _audience.Object,
            tracker: _tracker.Object,
            configuration: new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Dashboard:CustomerUrl"] = Dashboard }).Build());
    }

    private DomainEvent Add(string type, string tags, string data = "{}", Guid? tenant = null)
    {
        var evt = new DomainEvent
        {
            Id = Guid.NewGuid(), Type = type, TenantId = tenant ?? TenantId, Tags = tags, Data = data,
            CreatedAt = DateTime.UtcNow, SequenceNumber = _rows.Count + 1,
        };
        _rows.Add(evt);
        return evt;
    }

    private DocumentInstance AddDocument(string issueId, Guid? correlatingEvent = null)
    {
        var doc = new DocumentInstance
        {
            Id = Guid.NewGuid(), TenantId = TenantId, DocumentType = "implementation-plan", IssueId = issueId, Status = "in_review",
            Revision = 1, ProducedByRole = "developer", ProducedByAction = "plan", CorrelatingEventId = correlatingEvent,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        _documents.Setup(d => d.GetByIdAsync(TenantId, doc.Id, It.IsAny<CancellationToken>())).ReturnsAsync(doc);
        _documents.Setup(d => d.ListByIssueAsync(TenantId, issueId, It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { doc });
        return doc;
    }

    private Task<StatusSourceRecord?> Read(string kind, string id, Guid? user = null) =>
        Gatherer().ReadSourceAsync(TenantId, user ?? UserId, kind, id);

    private async Task<IReadOnlyList<StatusSourceRecord>> Gather(string question) =>
        (await Gatherer().GatherAsync(Guid.NewGuid(), new StatusAnswerRequest(TenantId, UserId, Guid.NewGuid(), question),
            StatusAnswerFlowSelector.Classify(question), Enum.GetValues<StatusSourceKind>(), attempt: 1)).Sources;

    // ── every link the answer gives opens the same record on a member's page ──

    [Test]
    public async Task Every_kind_of_source_links_to_a_page_that_shows_the_same_record()
    {
        Add("AGENT.RUN.SUCCESS", "{\"repository\":\"acme/shop\",\"correlationId\":\"r1\"}", "{\"issueId\":\"TAM-42\"}");
        Add(OrchestratorEvents.WorkflowDispatched, $"{{\"userId\":\"{UserId:D}\"}}", "{\"workflowInstanceId\":\"wf 1/a\",\"issueId\":\"TAM-42\"}");
        AddDocument("TAM-42");
        var item = new WorkItemEntity { Id = Guid.NewGuid(), Key = "TAM-42", Title = "Checkout", Status = "open", Kind = "issue" };
        _tracker.Setup(t => t.GetWorkItemByKeyAsync("TAM-42")).ReturnsAsync(item);
        _tracker.Setup(t => t.GetWorkItemAsync(item.Id)).ReturnsAsync(item);

        var sources = await Gather("Is TAM-42 done?");

        var kinds = new List<string>();
        foreach (var source in sources)
        {
            source.Link.Should().StartWith($"{Dashboard}/sources/");
            var path = new Uri(source.Link).AbsolutePath.Split('/');
            path.Should().HaveCount(4, source.Link);
            kinds.Add(path[2]);
            // ASP.NET Core decodes a route value, except an encoded slash.
            var routeValue = Uri.UnescapeDataString(path[3].Replace("%2F", "%252F"));
            var response = await Get(TenantId, UserId, path[2], routeValue);
            Status(response).Should().Be(200, source.Link);
            var page = (ChatEndpoints.StatusSourceView)((IValueHttpResult)response).Value!;
            page.Title.Should().Be(StatusAnswerFormatter.Clean(source.Title));
            page.State.Should().Be(source.State);
        }
        kinds.Distinct().Should().BeEquivalentTo(
            StatusSourcePage.Event, StatusSourcePage.Document, StatusSourcePage.Run, StatusSourcePage.WorkItem);
    }

    [Test]
    public void The_pages_the_answers_link_to_are_dashboard_routes_a_plain_member_can_open()
    {
        var app = File.ReadAllText(Path.Combine(DashboardSource(), "App.tsx"));
        var routes = app[app.IndexOf("<Routes>", StringComparison.Ordinal)..].Split("<Route").Skip(1)
            .Select(chunk => (Path: Regex.Match(chunk, "^\\s+path=\"([^\"]+)\"").Groups[1].Value, AdminOnly: chunk.Contains("TenantAdminGuard")))
            .ToList();

        routes.Should().Contain(r => r.Path == "/logs" && r.AdminOnly, "otherwise this test does not see the guard");
        foreach (var path in new[] { "/sources/:kind/:id", "/chat", "/tasks" })
            routes.Should().Contain(r => r.Path == path && !r.AdminOnly);
        File.ReadAllText(Path.Combine(DashboardSource(), "api", "sources.ts")).Should().Contain("/api/chat/sources/");
    }

    private static string DashboardSource()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Path.Combine(dir.FullName, "packages", "dashboard-user", "src") is var src && Directory.Exists(src))
                return src;
        throw new InvalidOperationException("packages/dashboard-user not found above the test directory.");
    }

    // ── the page keeps the answer's per-person rules ──

    [Test]
    public async Task An_event_page_opens_only_for_a_person_the_answer_would_show_it_to()
    {
        var mine = Add("ORCHESTRATOR.DECISION.MADE", $"{{\"userId\":\"{UserId:D}\"}}");
        var repo = Add("CI.RUN.FAILED", "{\"repository\":\"acme/shop\"}");
        (await Read(StatusSourcePage.Event, mine.Id.ToString())).Should().NotBeNull();
        (await Read(StatusSourcePage.Event, repo.Id.ToString())).Should().NotBeNull();

        var hidden = new Dictionary<string, DomainEvent>
        {
            ["another member's"] = Add("ORCHESTRATOR.DECISION.MADE", $"{{\"userId\":\"{OtherUser:D}\",\"repository\":\"acme/shop\"}}"),
            ["names no person or repository"] = Add("CI.RUN.FAILED", "{}"),
            ["a repository they cannot read"] = Add("CI.RUN.FAILED", "{\"repository\":\"acme/secret\"}"),
            ["another tenant's"] = Add("CI.RUN.FAILED", "{\"repository\":\"acme/shop\"}", tenant: Guid.NewGuid()),
            ["a question they may not answer"] = Add("AGENT_RUN.QUESTION.ASKED", "{\"repository\":\"acme/shop\"}", "{\"question\":\"Which key?\"}"),
            ["chat traffic"] = Add("CHAT.MESSAGE.SENT", $"{{\"userId\":\"{UserId:D}\"}}"),
        };
        foreach (var (why, evt) in hidden)
            (await Read(StatusSourcePage.Event, evt.Id.ToString())).Should().BeNull(why);
        (await Read(StatusSourcePage.Event, mine.Id.ToString(), Guid.Empty)).Should().BeNull("a page is always opened by a person");
    }

    [Test]
    public async Task A_run_page_opens_only_for_a_run_the_person_may_read_and_never_asks_the_engine_otherwise()
    {
        Add("WORKFLOW.STARTED", "{\"correlationId\":\"wf-mine\",\"repository\":\"acme/shop\"}");
        Add("WORKFLOW.STARTED", "{\"correlationId\":\"wf-secret\",\"repository\":\"acme/secret\"}");
        Add(OrchestratorEvents.WorkflowDispatched, $"{{\"userId\":\"{OtherUser:D}\"}}", "{\"workflowInstanceId\":\"wf-theirs\"}");

        (await Read(StatusSourcePage.Run, "wf-mine")).Should().NotBeNull();
        foreach (var id in new[] { "wf-secret", "wf-theirs", "wf-unknown" })
        {
            (await Read(StatusSourcePage.Run, id)).Should().BeNull(id);
            _elsa.Verify(e => e.GetWorkflowStatusAsync(id), Times.Never);
        }
    }

    [Test]
    public async Task A_document_page_is_checked_against_the_documents_own_repository()
    {
        (await Read(StatusSourcePage.Document, AddDocument("acme/shop#1").Id.ToString())).Should().NotBeNull();
        (await Read(StatusSourcePage.Document, AddDocument("acme/secret#1").Id.ToString())).Should().BeNull("the issue names the repository");
        var evt = Add("DOCUMENT.CREATED", "{\"repository\":\"acme/secret\"}");
        (await Read(StatusSourcePage.Document, AddDocument("7", evt.Id).Id.ToString())).Should().BeNull("its event names the repository");
        (await Read(StatusSourcePage.Document, Guid.NewGuid().ToString())).Should().BeNull();
    }

    [TestCase("event", "not-a-guid")]
    [TestCase("document", "../x")]
    [TestCase("work-item", "TAM-1")]
    [TestCase("secret", "1")]
    [TestCase("run", " ")]
    public async Task A_malformed_kind_or_id_is_not_found(string kind, string id) =>
        (await Read(kind, id)).Should().BeNull();

    // ── the endpoint ──

    private async Task<IResult> Get(Guid? tenant, Guid? user, string kind, string id)
    {
        var context = new Mock<ITenantContext>();
        context.SetupGet(c => c.TenantId).Returns(tenant);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(user is null ? [] : [new Claim("sub", user.Value.ToString())], "test"));
        return await ChatEndpoints.GetSource(kind, id, Gatherer(), context.Object, principal, CancellationToken.None);
    }

    private static int? Status(IResult result) => (result as IStatusCodeHttpResult)?.StatusCode;

    [Test]
    public async Task The_endpoint_takes_the_person_from_the_session_and_answers_404_for_hidden_and_missing_alike()
    {
        var evt = Add("CI.RUN.FAILED", "{\"repository\":\"acme/shop\"}", "{\"reason\":\"key ghp_abcdefghijklmnopqrstuvwxyz0123456789 refused\"}");
        var id = evt.Id.ToString();

        var ok = await Get(TenantId, UserId, "event", id);
        Status(ok).Should().Be(200);
        var view = (ChatEndpoints.StatusSourceView)((IValueHttpResult)ok).Value!;
        view.Repository.Should().Be("acme/shop");
        view.State.Should().Be("failed");
        view.Summary.Should().Contain("refused").And.NotContain("ghp_abcdefghijklmnopqrstuvwxyz0123456789");

        Status(await Get(null, UserId, "event", id)).Should().Be(404);
        Status(await Get(TenantId, null, "event", id)).Should().Be(401);
        var hidden = await Get(TenantId, OtherUser, "event", id);
        var missing = await Get(TenantId, UserId, "event", Guid.NewGuid().ToString());
        Status(hidden).Should().Be(404);
        ((IValueHttpResult)hidden).Value.Should().BeEquivalentTo(((IValueHttpResult)missing).Value);
    }
}
