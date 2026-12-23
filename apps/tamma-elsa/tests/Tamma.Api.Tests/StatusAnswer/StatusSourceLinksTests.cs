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
using Tamma.Platforms.Abstractions.Models;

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
    private Mock<IGitPlatformClient> _platform = null!;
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
        _events.Setup(e => e.ListByRunsAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string[]>(), It.IsAny<CancellationToken>())).CallBase();
        _events.Setup(e => e.ListByTagAsync(TenantId, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync((Guid _, string type, string tag, string value) =>
                _rows.Where(r => r.Type == type && r.Tags.Contains($"\"{tag}\":\"{value}\"")).ToList());
        _elsa = new Mock<IElsaWorkflowService>();
        _elsa.Setup(e => e.GetWorkflowStatusAsync(It.IsAny<string>()))
            .ReturnsAsync((string id) => new WorkflowStatus { InstanceId = id, WorkflowName = "single-issue-cycle", Status = "Running" });
        _documents = new Mock<IDocumentInstanceRepository>();
        _tracker = new Mock<ITrackerService>();
        _platform = new Mock<IGitPlatformClient>();
        _platform.Setup(p => p.GetIssueAsync("acme", "shop", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string _, string n, CancellationToken _) => new PlatformResult<Issue>.Ok(
                new Issue(n, "Gift cards", null, IssueState.Open, $"https://github.com/acme/shop/issues/{n}", [])));
        _audience = new Mock<ITaskAudienceResolver>();
        _audience.Setup(a => a.CanSeeAsync(UserId, It.IsAny<TaskRef>())).ReturnsAsync((Guid _, TaskRef t) => t.RepoKey is null or "acme/shop");
        _audience.Setup(a => a.EligibleAudienceAsync(It.IsAny<TaskRef>(), It.IsAny<string>())).ReturnsAsync(Array.Empty<AudienceMember>());
    }

    private readonly Mock<IChannelOutboxRepository> _outbox = new();

    private const string Accepts = """{"routing":"decide-self","decision":{"kind":"accept"},"reasoningSummary":"The plan covers it."}""";
    private const string Resolves = """{"routing":"disposition","disposition":"resolved","note":"n","reasoningSummary":"It can wait."}""";

    /// <summary>The events the Orchestrator itself emits for one acceptance request and one escalation about this repository.</summary>
    private async Task<(Guid Acceptance, Guid Escalation, List<DomainEvent> Events)> DecideAsync(string repository)
    {
        var rig = new Orchestrator.OrchestratorTestHarness.Rig(tenantId: TenantId);
        rig.Events.Setup(e => e.QueryAsync(It.IsAny<Guid?>(), It.IsAny<string?>(), null, It.IsAny<int>()))
            .ReturnsAsync((Guid? _, string? type, int? _, int _) => type == "ESCALATION.TRIGGERED"
                ? [new DomainEvent { Type = type, Tags = $"{{\"escalationId\":\"esc-1\",\"issueId\":\"{repository}#7\"}}" }] : []);
        rig.Runner.Enqueue(new Orchestrator.ScriptedTurnRunner.ScriptedTurn(Accepts));
        rig.Runner.Enqueue(new Orchestrator.ScriptedTurnRunner.ScriptedTurn(Resolves));
        var (acceptance, escalation) = (Guid.NewGuid(), Guid.NewGuid());
        await rig.Instance.HandleAcceptanceRequestAsync(Orchestrator.OrchestratorTestHarness.MakeRequest(issueId: $"{repository}#7"), acceptance);
        await rig.Instance.HandleEscalationAsync(
            new Tamma.Core.Documents.Channels.EscalationRaised("esc-1", "escalated", "[]", $"{repository}#7", null), escalation);
        var decided = rig.EmittedEvents.Where(e => e.Type is "ORCHESTRATOR.DECISION.MADE" or "ESCALATION.RESOLVED")
            .Select(e => Add(e.Type, e.Tags, e.Data)).ToList();
        decided.Should().HaveCount(3);
        return (acceptance, escalation, decided);
    }

    private void Saved(params (Guid Decision, string Reason)[] reasons) =>
        _outbox.Setup(o => o.GetDecisionReasonsAsync(TenantId, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(reasons.ToDictionary(r => r.Decision.ToString("D"), r => r.Reason));

    [Test]
    public async Task The_orchestrators_decisions_show_their_saved_reasons_or_say_there_is_none()
    {
        var (acceptance, escalation, shown) = await DecideAsync("acme/shop");
        var (hiddenOne, hiddenTwo, hidden) = await DecideAsync("acme/other");
        Saved((acceptance, "The plan covers it."), (hiddenOne, "Hidden."), (hiddenTwo, "Hidden."));

        foreach (var evt in shown)
            (await Read("event", evt.Id.ToString()))!.Record.Summary.Should().Be(evt.Data.Contains(escalation.ToString("D"))
                ? "Decided by the Orchestrator. No reason was saved for this decision."
                : "Decided by the Orchestrator: The plan covers it.");
        foreach (var evt in hidden)
            (await Read("event", evt.Id.ToString())).Should().BeNull("the person may not see that repository");
    }

    [Test]
    public async Task An_answer_has_the_reasons_only_for_a_person_who_may_see_the_decisions()
    {
        var (acceptance, escalation, _) = await DecideAsync("acme/shop");
        Saved((acceptance, "The plan covers it."), (escalation, "It can wait."));
        const string question = "what is the status of everything?";
        async Task<string> Texts(Guid person) => string.Join("\n", (await Gatherer().GatherAsync(
            Guid.NewGuid(), new StatusAnswerRequest(TenantId, person, Guid.NewGuid(), question), StatusAnswerFlowSelector.Classify(question),
            Enum.GetValues<StatusSourceKind>(), attempt: 1)).Sources.Select(s => s.Summary));

        (await Texts(UserId)).Should().Contain("Decided by the Orchestrator: The plan covers it.").And.Contain("Decided by the Orchestrator: It can wait.");
        (await Texts(Guid.NewGuid())).Should().NotContain("Orchestrator", "this person may not read the repository");
        (await Texts(Guid.Empty)).Should().Contain("Decided by the Orchestrator.", "the engine asked").And.NotContain("The plan covers it.").And.NotContain("It can wait.");
    }

    private LiveStatusAnswerSourceGatherer Gatherer()
    {
        var access = new Mock<IRepoAccessEvaluator>();
        access.Setup(a => a.GetEffectiveAccessLevelAsync(UserId, TenantId, null, "acme/shop", It.IsAny<CancellationToken>())).ReturnsAsync("view");
        var driver = new Mock<IGitPlatformDriver>();
        driver.SetupGet(d => d.Client).Returns(_platform.Object);
        var platforms = new Mock<IPlatformResolver>();
        platforms.Setup(p => p.ResolveForTenantAsync(TenantId, It.IsAny<CancellationToken>())).ReturnsAsync(driver.Object);
        return new LiveStatusAnswerSourceGatherer(
            _events.Object, _elsa.Object, _documents.Object, platforms.Object,
            NullLogger<LiveStatusAnswerSourceGatherer>.Instance, repoAccess: access.Object, audience: _audience.Object,
            tracker: _tracker.Object, outbox: _outbox.Object,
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

    /// <summary>The record of a run's own start.</summary>
    private void AddStart(string run, string repository) =>
        Add(OrchestratorEvents.WorkflowDispatched, $"{{\"workflowInstanceId\":\"{run}\",\"repository\":\"{repository}\"}}");

    private DocumentInstance AddDocument(string issueId, Guid? correlatingEvent = null)
    {
        var doc = new DocumentInstance
        {
            Id = Guid.NewGuid(), TenantId = TenantId, DocumentType = "plan", IssueId = issueId, Status = "in_review",
            Revision = 1, ProducedByRole = "developer", ProducedByAction = "plan-implementation", CorrelatingEventId = correlatingEvent,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        _documents.Setup(d => d.GetByIdAsync(TenantId, doc.Id, It.IsAny<CancellationToken>())).ReturnsAsync(doc);
        _documents.Setup(d => d.ListByIssueAsync(TenantId, issueId, It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { doc });
        return doc;
    }

    private Task<StatusSourceDetails?> Read(string kind, string id, Guid? user = null) =>
        Gatherer().ReadSourceAsync(TenantId, user ?? UserId, kind, id);

    private async Task<IReadOnlyList<StatusSourceRecord>> Gather(string question) =>
        (await Gatherer().GatherAsync(Guid.NewGuid(), new StatusAnswerRequest(TenantId, UserId, Guid.NewGuid(), question),
            StatusAnswerFlowSelector.Classify(question), Enum.GetValues<StatusSourceKind>(), attempt: 1)).Sources;

    // ── every link the answer gives opens the same record on a member's page ──

    [Test]
    public async Task Every_kind_of_source_links_to_a_page_that_shows_the_same_record()
    {
        Add("AGENT.RUN.SUCCESS", "{\"repository\":\"acme/shop\",\"correlationId\":\"r1\"}", "{\"issueId\":\"TAM-42\"}");
        Add(OrchestratorEvents.WorkflowDispatched, $"{{\"userId\":\"{UserId:D}\",\"workflowInstanceId\":\"wf 1/a\"}}", "{\"workflowInstanceId\":\"wf 1/a\",\"issueId\":\"TAM-42\"}");
        AddDocument("TAM-42");
        var item = new WorkItemEntity { Id = Guid.NewGuid(), Key = "TAM-42", Title = "Checkout", Status = "open", Kind = "issue" };
        _tracker.Setup(t => t.GetWorkItemByKeyAsync("TAM-42", UserId)).ReturnsAsync(item);
        _tracker.Setup(t => t.GetWorkItemAsync(item.Id, UserId)).ReturnsAsync(item);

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
        AddStart("wf-mine", "acme/shop");
        AddStart("wf-secret", "acme/secret");
        Add(OrchestratorEvents.WorkflowDispatched, $"{{\"userId\":\"{OtherUser:D}\",\"workflowInstanceId\":\"wf-theirs\"}}", "{\"workflowInstanceId\":\"wf-theirs\"}");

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
        view.StateText.Should().Be("Failed");
        view.Summary.Should().Contain("refused").And.NotContain("ghp_abcdefghijklmnopqrstuvwxyz0123456789");

        Status(await Get(null, UserId, "event", id)).Should().Be(404);
        Status(await Get(TenantId, null, "event", id)).Should().Be(401);
        var hidden = await Get(TenantId, OtherUser, "event", id);
        var missing = await Get(TenantId, UserId, "event", Guid.NewGuid().ToString());
        Status(hidden).Should().Be(404);
        ((IValueHttpResult)hidden).Value.Should().BeEquivalentTo(((IValueHttpResult)missing).Value);
    }

    // ── when it changed, not when it was read ──

    [Test]
    public async Task A_page_says_when_the_thing_itself_changed_and_nothing_when_that_is_not_known()
    {
        var weeksAgo = DateTime.UtcNow.AddDays(-21);
        async Task<DateTimeOffset?> Changed(string kind, string id) =>
            ((ChatEndpoints.StatusSourceView)((IValueHttpResult)await Get(TenantId, UserId, kind, id)).Value!).ChangedAt;

        var item = new WorkItemEntity { Id = Guid.NewGuid(), Key = "TAM-42", Title = "Refund", Status = "todo", Kind = "story", UpdatedAt = weeksAgo };
        _tracker.Setup(t => t.GetWorkItemAsync(item.Id, UserId)).ReturnsAsync(item);
        (await Changed("work-item", item.Id.ToString())).Should().Be(new DateTimeOffset(weeksAgo));

        AddStart("wf-mine", "acme/shop");
        (await Changed("run", "wf-mine")).Should().BeNull("the engine gave no time");
        _elsa.Setup(e => e.GetWorkflowStatusAsync("wf-mine"))
            .ReturnsAsync(new WorkflowStatus { WorkflowName = "debugging", Status = "Running", SubStatus = "Suspended", UpdatedAt = weeksAgo });
        (await Changed("run", "wf-mine")).Should().Be(new DateTimeOffset(weeksAgo));
        _elsa.Setup(e => e.GetWorkflowStatusAsync("wf-mine"))
            .ReturnsAsync(new WorkflowStatus { WorkflowName = "debugging", Status = "Finished", CompletedAt = weeksAgo, UpdatedAt = DateTime.UtcNow });
        (await Changed("run", "wf-mine")).Should().Be(new DateTimeOffset(weeksAgo));

        var doc = AddDocument("acme/shop#43");
        doc.UpdatedAt = weeksAgo;
        (await Changed("document", doc.Id.ToString())).Should().Be(new DateTimeOffset(weeksAgo));
        var evt = Add("CI.RUN.FAILED", "{\"repository\":\"acme/shop\"}");
        evt.CreatedAt = weeksAgo;
        (await Changed("event", evt.Id.ToString())).Should().Be(new DateTimeOffset(weeksAgo));
    }

    // ── work items follow the tracker's own rule ──

    [Test]
    public async Task A_work_item_the_list_hides_from_the_person_is_not_found_and_not_linked()
    {
        var item = new WorkItemEntity { Id = Guid.NewGuid(), Key = "TAM-42", Title = "Private", Status = "in_progress", Kind = "story", CreatedByUserId = OtherUser };
        var repository = new Mock<IWorkItemRepository>();
        repository.Setup(r => r.GetAsync(item.Id)).ReturnsAsync(item);
        repository.Setup(r => r.GetByKeyAsync("TAM-42")).ReturnsAsync(item);
        _audience.Setup(a => a.CanSeeAsync(It.IsAny<Guid>(), It.Is<TaskRef>(t => t.IssueId == null && t.RepoKey == null)))
            .ReturnsAsync(false);
        var tenant = new Mock<ITenantContext>();
        tenant.SetupGet(c => c.TenantId).Returns(TenantId);
        var projects = new Mock<IProjectRepository>();
        projects.Setup(p => p.GetAsync(It.IsAny<Guid>())).ReturnsAsync(new ProjectEntity { Key = "TAM", Name = "Tam" });
        ITrackerService service = new TrackerService(
            projects.Object, repository.Object, Mock.Of<ITrackerPreferenceRepository>(),
            new WorkItemVisibility(projects.Object, _audience.Object, new UserRepoScopeCache(TimeProvider.System), tenant.Object), tenant.Object);
        _tracker.Setup(t => t.GetWorkItemAsync(It.IsAny<Guid>(), It.IsAny<Guid?>())).Returns((Guid id, Guid? viewer) => service.GetWorkItemAsync(id, viewer));
        _tracker.Setup(t => t.GetWorkItemByKeyAsync(It.IsAny<string>(), It.IsAny<Guid?>())).Returns((string key, Guid? viewer) => service.GetWorkItemByKeyAsync(key, viewer));
        var doc = AddDocument("TAM-42");

        Status(await Get(TenantId, UserId, "work-item", item.Id.ToString())).Should().Be(404);
        (await Read(StatusSourcePage.Document, doc.Id.ToString()))!.Links.Should().BeEmpty();
        (await Gather("Is TAM-42 done?")).Should().NotContain(s => s.Kind == StatusSourceKind.TrackerIssue);
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", UserId.ToString())], "test")) };
        Status(await TrackerEndpoints.GetWorkItem(item.Id, service, http)).Should().Be(404);
        Status(await TrackerEndpoints.GetWorkItemByKey("TAM-42", service, http)).Should().Be(404);
        Status(await TrackerEndpoints.GetTimeline(item.Id, null, null, service, http.User)).Should().Be(404);

        item.CreatedByUserId = UserId;
        Status(await Get(TenantId, UserId, "work-item", item.Id.ToString())).Should().Be(200);
        (await Read(StatusSourcePage.Document, doc.Id.ToString()))!.Links.Should().ContainSingle();
        Status(await TrackerEndpoints.GetWorkItem(item.Id, service, http)).Should().Be(200);
    }

    // ── redacted before it is reworded ──

    [Test]
    public async Task A_credential_in_an_event_is_hidden_before_codes_are_turned_into_words()
    {
        const string secret = "sk_live_abcdef-ghijkl";
        var evt = Add("CI.RUN.FAILED", "{\"repository\":\"acme/shop\"}", $"{{\"reason\":\"{secret}\",\"error\":\"{secret}\",\"detail\":{{\"apiKey\":\"plainvalue\",\"type\":\"{secret}\"}}}}");

        var page = (await Read(StatusSourcePage.Event, evt.Id.ToString()))!;

        page.Record.Summary.Should().Be("[REDACTED]");
        string.Join('\n', page.Sections.Select(s => s.Text)).ToLowerInvariant().Should().Contain("[redacted]").And.NotContainAny("sk", "abcdef", "plainvalue");
    }

    // ── plain words, and the real thing ──

    [TestCase("CODE.GENERATED.SUCCESS", "حدث: نجح — توليد الشيفرة")]
    [TestCase("GIT.COMMIT.SUCCESS", "حدث: نجح — حفظ التغييرات في Git")]
    [TestCase("DEPLOY.PIPELINE.FAILED", "حدث: فشل — النشر")]
    [TestCase("BRANCH.CREATED.SUCCESS", "حدث: نجح — إنشاء الفرع")]
    [TestCase("NEWTHING.MADE.SUCCESS", "حدث: نجح — «Newthing made»")]
    public async Task An_arabic_answer_says_what_an_event_was_about(string type, string expected)
    {
        Add(type, "{\"repository\":\"acme/shop\"}");
        const string question = "ما حالة المشروع؟";
        var classification = StatusAnswerFlowSelector.Classify(question);
        var (sources, kinds) = await Gatherer().GatherAsync(Guid.NewGuid(), new StatusAnswerRequest(TenantId, UserId, Guid.NewGuid(), question),
            classification, Enum.GetValues<StatusSourceKind>(), attempt: 1);

        StatusAnswerFormatter.BuildDraft(Guid.NewGuid(), classification, StatusAnswerReconciler.Reconcile(sources, kinds)).RenderedReply
            .Should().Contain(expected);
    }

    [TestCase("What is the status of acme/shop#43?", "Plan, written by the developer (acme/shop#43, version 1): Waiting for review")]
    [TestCase("ما حالة acme/shop#43؟", "الخطة، أعدّها المطوّر (acme/shop#43، النسخة 1): بانتظار المراجعة")]
    public async Task An_answer_uses_words_and_no_codes(string question, string expected)
    {
        AddDocument("acme/shop#43");
        Add("CI.RUN.FAILED", "{\"repository\":\"acme/shop\",\"issueId\":\"43\"}", "{\"reason\":\"max-iterations-reached\"}");
        Add(OrchestratorEvents.WorkflowDispatched, $"{{\"userId\":\"{UserId:D}\"}}", "{\"workflowInstanceId\":\"wf-7f3a\",\"issueId\":\"acme/shop#43\"}");
        var classification = StatusAnswerFlowSelector.Classify(question);
        var (sources, kinds) = await Gatherer().GatherAsync(Guid.NewGuid(), new StatusAnswerRequest(TenantId, UserId, Guid.NewGuid(), question),
            classification, Enum.GetValues<StatusSourceKind>(), attempt: 1);

        var reply = StatusAnswerFormatter.BuildDraft(Guid.NewGuid(), classification, StatusAnswerReconciler.Reconcile(sources, kinds)).RenderedReply;

        reply.Should().Contain(expected);
        var words = Regex.Replace(reply, "https?://\\S+", string.Empty);
        words.Should().NotMatchRegex("[a-z]_[a-z]|Status=|Kind=|[A-Z]+\\.[A-Z]+|single-issue|wf-7f3a|max-iter");
        if (classification.Arabic) words.Replace("acme/shop", "").Should().NotMatchRegex("reviewer|developer|waiting|running|failed");
    }

    [Test]
    public async Task A_document_page_shows_its_text_redacted_and_links_to_its_issue()
    {
        var doc = AddDocument("acme/shop#43");
        doc.BodyJson = """
            {"tasks":[{"id":"t1","description":"Refund to\ngift card\u202E","files":["src/refund.ts"],"dependsOn":[]}],
             "notes":"token: ghp_abcdefghijklmnopqrstuvwxyz0123456789"}
            """;

        var page = (await Read(StatusSourcePage.Document, doc.Id.ToString()))!;

        page.Sections.Select(s => s.Heading).Should().Equal("Tasks", "Notes");
        page.Sections[0].Text.Should().Contain("Refund to\ngift card").And.Contain("src/refund.ts").And.NotContain("\u202E").And.NotContain("Depends");
        page.Sections[1].Text.Should().Be("token: [REDACTED]");
        page.Links.Should().Equal(new StatusSourceLink("Open issue #43", "https://github.com/acme/shop/issues/43"));
    }

    [Test]
    public async Task A_run_page_shows_what_happened_but_only_what_the_person_may_read()
    {
        AddStart("wf-mine", "acme/shop");
        Add("WORKFLOW.STARTED", "{\"correlationId\":\"wf-mine\",\"repository\":\"acme/shop\",\"issueId\":\"41\"}");
        Add("CODE.GENERATED.SUCCESS", "{\"correlationId\":\"wf-mine\",\"repository\":\"acme/shop\"}", "{\"summary\":\"3 files changed\"}");
        Add("AGENT_RUN.QUESTION.ASKED", "{\"correlationId\":\"wf-mine\",\"repository\":\"acme/shop\"}", "{\"question\":\"Which key?\"}");
        Add("CODE.GENERATED.SUCCESS", "{\"correlationId\":\"wf-mine\",\"repository\":\"acme/secret\"}");

        var page = (await Read(StatusSourcePage.Run, "wf-mine"))!;

        page.Record.Title.Should().Be("Single issue cycle for acme/shop#41");
        page.Steps.Select(s => s.Text).Should().Equal("Code generated: 3 files changed", "Workflow started");
        page.Links.Should().ContainSingle().Which.Url.Should().Be("https://github.com/acme/shop/issues/41");
    }

    [Test]
    public async Task A_page_opens_without_the_link_when_the_platform_fails_and_never_links_to_a_script()
    {
        var doc = AddDocument("acme/shop#43");
        _platform.Setup(p => p.GetIssueAsync("acme", "shop", "43", It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("down"));
        (await Read(StatusSourcePage.Document, doc.Id.ToString()))!.Links.Should().BeEmpty();

        var item = new WorkItemEntity
        {
            Id = Guid.NewGuid(), Key = "TAM-42", Title = "Refund", Status = "in_progress", Kind = "story", Priority = "high",
            Description = "Refund to the card", ExternalRefJson = "{\"url\":\"javascript:alert(1)\"}",
        };
        _tracker.Setup(t => t.GetWorkItemAsync(item.Id, UserId)).ReturnsAsync(item);
        var page = (await Read(StatusSourcePage.WorkItem, item.Id.ToString()))!;
        page.Links.Should().BeEmpty();
        page.Record.Summary.Should().Be("Story, high priority");
        page.Sections.Should().Equal(new StatusSourceSection("Description", "Refund to the card"));
    }
}
