using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Tamma.Activities.AgentDispatch;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Actions;
using Tamma.Api.Services.Analytics;
using Tamma.Api.Services.Engine;
using Tamma.Api.Services.Engine.Lifecycle;
using Tamma.Api.Services.Engine.Replay;
using Tamma.Api.Services.Runner;
using Tamma.Api.Services.Streaming;
using Tamma.Api.Tests.Infrastructure;
using Tamma.Core.Actions;
using Tamma.Core.AgentDispatch.Resume;
using Tamma.Data;
using Tamma.Data.Abstractions;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Access;

/// <summary>
/// Who may read events, runs, logs and what a named repository holds, through the endpoints themselves on a
/// small server. The organization has a restricted repository (<c>Acme/Vault</c>) and an open one. The real
/// <see cref="TaskAudienceResolver"/> decides.
/// </summary>
[TestFixture]
public sealed class EventEndpointAccessTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Agent = Guid.NewGuid();
    private static readonly Guid VaultRun = Guid.NewGuid();
    private static readonly Guid OpenRun = Guid.NewGuid();
    private static readonly Guid UnnamedRun = Guid.NewGuid();
    private static readonly Guid VaultRepo = Guid.NewGuid();
    private static readonly Dictionary<string, Guid> People = new() { ["outsider"] = Guid.NewGuid(), ["granted"] = Guid.NewGuid(), ["admin"] = Guid.NewGuid() };

    private const string Vault = "vault-text";
    private const string Open = "open-text";
    private const string Unnamed = "unnamed-text";

    private List<DomainEvent> _events = null!;
    private List<WorkflowInstance> _runs = null!;
    private Mock<IRepoAccessRepository> _repos = null!;
    private Mock<IEngineGitCallbackService> _git = null!;
    private InMemoryDbFixture _db = null!;
    private InMemoryEngineLifecycleBus _bus = null!;
    private WebApplication _app = null!;
    private long _sequence;

    [SetUp]
    public async Task SetUp()
    {
        _sequence = 0;
        _events =
        [
            Event("CYCLE.RESULT", new { workflowInstanceId = OpenRun, correlationId = OpenRun, repository = "acme/open", agentId = Agent }, new { note = Open }),
            Event("CYCLE.RESULT", new { workflowInstanceId = VaultRun, correlationId = VaultRun, agentId = Agent }, new { repository = "acme/VAULT", note = Vault }),
            Event("CYCLE.RESULT", new { workflowInstanceId = UnnamedRun, correlationId = UnnamedRun, agentId = Agent }, new { note = Unnamed }),
        ];
        _runs = [Run(OpenRun, Open), Run(VaultRun, Vault), Run(UnnamedRun, Unnamed)];

        var vault = new RegisteredRepo { Id = VaultRepo, TenantId = Tenant, RepoFullName = "Acme/Vault", Visibility = "restricted" };
        var open = new RegisteredRepo { Id = Guid.NewGuid(), TenantId = Tenant, RepoFullName = "acme/open", Visibility = "tenant" };
        _repos = new Mock<IRepoAccessRepository>();
        _repos.Setup(r => r.GetUserRepoScopeAsync(Tenant, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, Guid user, CancellationToken _) => new UserRepoScopeSnapshotData(
                [vault, open], user == People["granted"] ? [new RepoGrantEntry(vault.Id, RepoAccessLevels.Read)] : []));
        _repos.Setup(r => r.ListReposByTenantAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync([vault, open]);
        _repos.Setup(r => r.GetRepoByIdAsync(Tenant, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, Guid id, CancellationToken _) => new[] { vault, open }.FirstOrDefault(r => r.Id == id));
        _repos.Setup(r => r.ListGrantsByRepoAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var members = new Mock<ITenantMembershipRepository>();
        members.Setup(m => m.GetRoleAsync(Tenant, It.IsAny<Guid>())).ReturnsAsync((Guid _, Guid user) =>
            user == People["admin"] ? "admin" : People.ContainsValue(user) ? "member" : null);

        _db = new InMemoryDbFixture();
        foreach (var (run, text) in new[] { (OpenRun, Open), (VaultRun, Vault), (UnnamedRun, Unnamed) })
        {
            _db.Cp.Alerts.Add(new Alert { Id = Guid.NewGuid(), TenantId = Tenant, Title = text, Description = text, Severity = "warning", Status = "open", CorrelationId = run.ToString(), CreatedAt = DateTime.UtcNow });
            _db.Cp.ActionAuthorizations.Add(new ActionAuthorization
            {
                Id = Guid.NewGuid(), TenantId = Tenant, CorrelationId = run.ToString(), TargetKind = "action", TargetKey = "made:up", State = "pending", Reason = text, RequestedAtUtc = DateTime.UtcNow,
            });
        }
        await _db.Cp.SaveChangesAsync();
        _bus = new InMemoryEngineLifecycleBus();
        _app = await StartAsync(members.Object);
    }

    [TearDown]
    public async Task TearDown()
    {
        await _app.DisposeAsync();
        await _db.DisposeAsync();
        _bus.Dispose();
    }

    private async Task<WebApplication> StartAsync(ITenantMembershipRepository members)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var tenant = new Mock<ITenantContext>();
        tenant.SetupGet(t => t.TenantId).Returns(Tenant);
        _git = new Mock<IEngineGitCallbackService>();
        _git.Setup(g => g.ListIssuesAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(GitHubCallbackResult<IssueListResult>.Ok(new IssueListResult([], 0)));
        var principals = new Mock<IGovernancePrincipalResolver>();
        principals.Setup(p => p.ResolveAsync(It.IsAny<ClaimsPrincipal?>(), It.IsAny<CancellationToken>())).ReturnsAsync(GovernancePrincipal.ForTenant(Tenant));
        var usage = new Mock<ITenantAnalyticsService>();
        usage.Setup(u => u.GetBreakdownAsync(Tenant, It.IsAny<AnalyticsWindow>(), AnalyticsDimension.Repo, It.IsAny<AnalyticsMetric>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, AnalyticsWindow w, AnalyticsDimension _, AnalyticsMetric _, int limit, CancellationToken _) => new BreakdownResponse(
                Tenant, w.From, w.To, "repo", "tokens", limit,
                new[] { "acme/vault", "acme/open", null }.Select(name => new BreakdownRow(name, 1, 1, 1, 1, 1, 1, 1, 1, 1)).Take(limit).ToList()));
        var resume = new Mock<ITaskLoopReEntryService>();
        resume.Setup(r => r.ReconstructAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(TaskLoopResumePosition.Start(TaskResumeBasis.NoRuns, "made up"));
        var runner = new Mock<IRunnerScaffoldService>();
        runner.Setup(r => r.GetStatusAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid? _, string repo, CancellationToken _) => new RunnerStatusResult { Success = true, Mode = "saas", Repo = repo, ShippedVersion = "1" });

        var services = builder.Services;
        services.AddRouting().AddHttpContextAccessor();
        services.AddSingleton(tenant.Object).AddSingleton(_repos.Object).AddSingleton(members).AddSingleton(Events().Object).AddSingleton(Runs().Object)
            .AddSingleton(_git.Object).AddSingleton(principals.Object).AddSingleton(usage.Object).AddSingleton(resume.Object).AddSingleton(runner.Object)
            .AddSingleton(Mock.Of<IInstallationRepository>()).AddSingleton<ILlmRunStreamBus, LlmRunStreamBus>().AddSingleton(TimeProvider.System)
            .AddSingleton<IEngineLifecycleBus>(_bus).AddSingleton<IContextStore, InMemoryContextStore>()
            .AddSingleton<ITenantDbContextFactory>(_db.Factory).AddSingleton<IEngineRegistry>(Mock.Of<IEngineRegistry>(r =>
                r.ListAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()) == Task.FromResult<IReadOnlyList<EngineInfo>>(Array.Empty<EngineInfo>())))
            .AddSingleton<ControlPlaneDbContext>(_db.Cp).AddSingleton<IDbContextFactory<ControlPlaneDbContext>>(new CpFactory(_db))
            .AddSingleton<IUserRepoScopeCache>(new UserRepoScopeCache(TimeProvider.System))
            .AddScoped<IReplayService, ReplayService>().AddScoped<RepoAccessService>()
            .AddScoped<IRepoAccessEvaluator, TaskAudienceResolver>().AddScoped<EventAccess>()
            .AddScoped(sp => new CallerAccess(sp.GetRequiredService<EventAccess>(), sp.GetRequiredService<IRepoAccessEvaluator>(),
                sp.GetRequiredService<IEventRepository>(), () => sp.GetRequiredService<IHttpContextAccessor>().HttpContext?.User));

        var app = builder.Build();
        app.Use((http, next) =>
        {
            var who = http.Request.Headers["who"].ToString();
            Claim[] claims = who == "engine" ? [new("scope", "service")]
                : [new(ClaimTypes.NameIdentifier, (People.TryGetValue(who, out var id) ? id : Guid.NewGuid()).ToString())];
            http.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
            return next(http);
        });
        app.MapGet("/history", EngineEndpoints.GetHistory);
        app.MapGet("/query", EngineEndpoints.QueryEvents);
        app.MapGet("/cycles", EngineEndpoints.GetCycleResults);
        app.MapGet("/state", EngineEndpoints.GetEventsState);
        app.MapGet("/logs", EngineEndpoints.GetEventsLogs);
        app.MapPost("/context", EngineEndpoints.StoreContext);
        app.MapGet("/context/{issueNumber:int}", EngineEndpoints.GetContext);
        app.MapPost("/query-context", EngineEndpoints.QueryContext);
        app.MapGet("/replay/{correlationId}", EngineEndpoints.ReplayRun)
            .RequireRunRead("correlationId", correlationId => Results.NotFound(new { error = "run not found", correlationId }));
        app.MapGet("/runs", ReposRunsEndpoints.ListRuns);
        app.MapGet("/runs/{runId:guid}", ReposRunsEndpoints.GetRunDetail).RequireRunRead("runId", _ => Results.NotFound(new { error = "run_not_found" }));
        app.MapGet("/instances", WorkflowEndpoints.ListInstances);
        app.MapGet("/instances/{id:guid}/events", WorkflowEndpoints.GetInstanceEvents).RequireRunRead("id", _ => Results.NotFound(new { error = "Instance not found" }));
        app.MapGet("/stream/{correlationId}", LlmRunStreamEndpoints.StreamRun).RequireRunRead("correlationId", _ => Results.StatusCode(404));
        app.MapGet("/summary", DashboardEndpoints.GetSummary);
        app.MapGet("/org/{tenantId:guid}/summary", UserDashboardEndpoints.GetOrgSummary);
        app.MapGet("/org/{tenantId:guid}/runs", UserDashboardEndpoints.GetRecentRuns);
        app.MapGet("/org/{tenantId:guid}/agents/{agentId:guid}/runs", AgentTrailEndpoints.ListRuns);
        app.MapGet("/org/{tenantId:guid}/agents/{agentId:guid}/trail", AgentTrailEndpoints.ListTrail);
        app.MapGet("/org/{tenantId:guid}/alerts", AlertEndpoints.ListTenantAlerts);
        app.MapGet("/org/{tenantId:guid}/alerts/{id:guid}", AlertEndpoints.GetTenantAlert);
        app.MapGet("/org/{tenantId:guid}/repos", RepoAccessEndpoints.ListRepos);
        app.MapGet("/org/{tenantId:guid}/repos/{repoId:guid}/grants", RepoAccessEndpoints.ListGrants);
        app.MapGet("/usage", TenantAnalyticsEndpoints.GetBreakdown);
        app.MapGet("/authorizations", ActionAuthorizationEndpoints.ListAuthorizations);
        app.MapGet("/issues", EngineEndpoints.GetIssues).RequireRepositoryRead("repo");
        app.MapGet("/resume/{issueNumber:int}", TaskResumeEndpoints.GetTaskResume).RequireRepositoryRead("repository");
        app.MapGet("/repos/{owner}/{repo}/runner", RunnerScaffoldEndpoints.GetStatus).RequireRouteRepositoryRead();
        await app.StartAsync();
        return app;
    }

    private sealed class CpFactory(InMemoryDbFixture db) : IDbContextFactory<ControlPlaneDbContext>
    {
        public ControlPlaneDbContext CreateDbContext() => db.NewCpContext();
    }

    private DomainEvent Event(string type, object tags, object data) => new()
    {
        Id = Guid.NewGuid(), Type = type, TenantId = Tenant, Tags = JsonSerializer.Serialize(tags), Data = JsonSerializer.Serialize(data),
        IssueNumber = 7, CreatedAt = DateTime.UtcNow, SequenceNumber = ++_sequence,
    };

    private WorkflowInstance Run(Guid id, string activity) => new()
    {
        Id = id, DefinitionId = Guid.NewGuid(), TenantId = Tenant, Status = "running", CurrentActivity = activity, CreatedAt = DateTime.UtcNow,
    };

    private Mock<IEventRepository> Events()
    {
        IEnumerable<DomainEvent> Newest(string? type, long? before) => _events
            .Where(e => (type is null || e.Type.StartsWith(type)) && (before is null || e.SequenceNumber < before)).OrderByDescending(e => e.SequenceNumber);
        bool Of(DomainEvent e, string? run) => run is null || e.Tags.Contains(run);

        var events = new Mock<IEventRepository>();
        events.Setup(e => e.QueryAsync(It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<int>()))
            .ReturnsAsync((Guid? _, string? type, int? _, int limit) => Newest(type, null).Take(limit).ToList());
        events.Setup(e => e.QueryWithPaginationAsync(It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync((Guid? _, string? type, int? _, int limit, int offset) => (Newest(type, null).Skip(offset).Take(limit).ToList(), _events.Count));
        events.Setup(e => e.QueryEventsAsync(Tenant, It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<DateTimeOffset?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<bool>()))
            .ReturnsAsync((Guid _, string? type, bool _, string? run, string? _, DateTimeOffset? _, DateTimeOffset? _, long? before, int limit, bool total) =>
                (Newest(type, before).Where(e => Of(e, run)).Take(limit).ToList(), total ? _events.Count : null));
        // The query may give rows the person can't read: the check decides on each.
        events.Setup(e => e.ListForReaderAsync(Tenant, It.IsAny<EventSearch>(), It.IsAny<EventReader>(), It.IsAny<long?>(), It.IsAny<int>()))
            .ReturnsAsync((Guid _, EventSearch search, EventReader _, long? before, int limit) => Newest(search.Type, before).Where(e => Of(e, search.CorrelationId)).Take(limit).ToList());
        events.Setup(e => e.QueryAgentTrailAsync(Tenant, Agent, It.IsAny<string?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<DateTimeOffset?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<bool>()))
            .ReturnsAsync((Guid _, Guid _, string? _, DateTimeOffset? _, DateTimeOffset? _, string? _, string? _, string? _, long? before, int limit, bool total) =>
                (Newest(null, before).Take(limit).ToList(), total ? _events.Count : null));
        events.Setup(e => e.ListByTagAsync(Tenant, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync([]);
        events.Setup(e => e.ListRunFieldsAsync(Tenant, It.IsAny<string>(), It.IsAny<string[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, string run, string[] _, CancellationToken _) => _events.Where(e => Of(e, run)).Select(e => new EventFields(e.Tags, e.Data)).ToList());
        events.Setup(e => e.ExistsByCorrelationIdAsync(Tenant, It.IsAny<string>())).ReturnsAsync((Guid _, string run) => _events.Any(e => Of(e, run)));
        events.Setup(e => e.ListByCorrelationIdAsync(Tenant, It.IsAny<string>()))
            .ReturnsAsync((Guid _, string run) => [.. _events.Where(e => Of(e, run)), Event("AGENT.RUN.SUCCESS", new { }, new { })]);
        events.Setup(e => e.ListByCorrelationIdAsync(Tenant, It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync((Guid _, string run, int _) => (_events.Where(e => Of(e, run)).ToList(), false));
        return events;
    }

    private Mock<IWorkflowRepository> Runs()
    {
        var runs = new Mock<IWorkflowRepository>();
        runs.Setup(r => r.ListDefinitionsAsync()).ReturnsAsync([]);
        runs.Setup(r => r.GetInstanceAsync(It.IsAny<Guid>())).ReturnsAsync((Guid id) => _runs.FirstOrDefault(r => r.Id == id));
        runs.Setup(r => r.ListInstancesAsync(It.IsAny<Guid?>(), Tenant, It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync((Guid? _, Guid? _, int page, int size) => (_runs.Skip((page - 1) * size).Take(size).ToList(), _runs.Count));
        return runs;
    }

    private async Task<(int Status, string Body)> GetAsync(string who, string path)
    {
        using var client = _app.GetTestClient();
        client.DefaultRequestHeaders.Add("who", who);
        using var response = await client.GetAsync(path);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private void BreakTheCheck() => _repos.Setup(r => r.GetUserRepoScopeAsync(Tenant, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
        .ThrowsAsync(new InvalidOperationException("made-up database error"));

    private static string At(string path) => path.Replace("{t}", Tenant.ToString()).Replace("{a}", Agent.ToString());

    /// <summary>Lists that show each event's or run's own text.</summary>
    private static readonly string[] Lists =
    [
        "/history", "/query", "/cycles", "/runs", "/instances", "/org/{t}/runs", "/org/{t}/agents/{a}/trail", "/org/{t}/alerts", "/authorizations",
    ];

    /// <summary>One run's page; {0} is the run.</summary>
    private static readonly string[] RunPages = ["/replay/{0}", "/runs/{0}", "/instances/{0}/events", "/stream/{0}"];

    private static readonly string[] RepositoryPages = ["/issues?repo={0}", "/resume/7?branch=b&repository={0}", "/repos/{0}/runner"];

    [Test]
    public async Task A_list_holds_only_what_the_person_may_read(
        [ValueSource(nameof(Lists))] string path, [Values("outsider", "granted", "admin", "engine")] string who)
    {
        var (status, body) = await GetAsync(who, At(path));

        status.Should().Be(200, body);
        body.Contains(Open).Should().BeTrue(body);
        body.Contains(Vault).Should().Be(who != "outsider", body);
        body.Contains(Unnamed).Should().Be(who is "admin" or "engine", body);
    }

    [TestCase("/summary", "recentEvents")]
    [TestCase("/org/{t}/summary", "recentEvents")]
    [TestCase("/org/{t}/agents/{a}/runs", "items")]
    public async Task Lists_without_texts_count_only_what_the_person_may_read(string path, string list)
    {
        foreach (var (who, count) in new[] { ("outsider", 1), ("granted", 2), ("admin", 3) })
        {
            var (status, body) = await GetAsync(who, At(path));
            status.Should().Be(200, body);
            JsonDocument.Parse(body).RootElement.EnumerateObject().Single(p => p.Name.Equals(list, StringComparison.OrdinalIgnoreCase))
                .Value.GetArrayLength().Should().Be(count, who);
        }
    }

    [TestCaseSource(nameof(RunPages))]
    public async Task A_run_the_person_may_not_read_answers_like_one_that_does_not_exist(string path)
    {
        var unknown = Guid.NewGuid();
        var missing = await GetAsync("outsider", string.Format(path, unknown));
        missing.Status.Should().Be(404);
        (await GetAsync("admin", string.Format(path, unknown))).Should().Be(missing);

        foreach (var hidden in new[] { VaultRun, UnnamedRun })
        {
            var (status, body) = await GetAsync("outsider", string.Format(path, hidden));
            (status, body.Replace(hidden.ToString(), unknown.ToString())).Should().Be(missing);
        }
        (await GetAsync("outsider", string.Format(path, OpenRun))).Status.Should().Be(200);
        (await GetAsync("granted", string.Format(path, VaultRun))).Status.Should().Be(200);
        (await GetAsync("admin", string.Format(path, UnnamedRun))).Status.Should().Be(200);
        (await GetAsync("engine", string.Format(path, VaultRun))).Status.Should().Be(200);
    }

    [Test]
    public async Task A_runs_events_page_holds_that_runs_events()
    {
        var (_, body) = await GetAsync("admin", $"/instances/{VaultRun}/events");
        body.Should().Contain(Vault).And.NotContain(Open);
    }

    [TestCaseSource(nameof(RepositoryPages))]
    public async Task A_repository_the_person_may_not_read_answers_like_one_that_does_not_exist(string path)
    {
        var missing = await GetAsync("outsider", string.Format(path, "acme/none"));
        missing.Status.Should().Be(404);

        foreach (var name in new[] { "Acme/Vault", "acme/vault" })
        {
            (await GetAsync("outsider", string.Format(path, name))).Should().Be(missing);
            (await GetAsync("granted", string.Format(path, name))).Status.Should().Be(200);
            (await GetAsync("admin", string.Format(path, name))).Status.Should().Be(200);
            (await GetAsync("engine", string.Format(path, name))).Status.Should().Be(200);
        }
        (await GetAsync("outsider", string.Format(path, "acme/open"))).Status.Should().Be(200);
    }

    [Test]
    public async Task A_check_that_fails_is_a_503_and_nothing_is_read()
    {
        BreakTheCheck();
        var paths = Lists.Concat(RunPages.Select(p => string.Format(p, OpenRun))).Concat(RepositoryPages.Select(p => string.Format(p, "acme/open")))
            .Concat(["/summary", "/org/{t}/summary", "/state", "/logs", "/context/7", "/usage?dimension=repo", "/org/{t}/repos", $"/org/{{t}}/repos/{VaultRepo}/grants"]);
        foreach (var path in paths)
        {
            var (status, body) = await GetAsync("granted", At(path));
            status.Should().Be(503, path);
            body.Should().Contain("access_check_failed").And.NotContain("made-up");
        }
    }

    [Test]
    public async Task A_member_pages_through_the_events_they_may_read()
    {
        // Newer events of the restricted repository fill several pages of the search.
        for (var i = 0; i < 450; i++) _events.Add(Event("CYCLE.RESULT", new { repository = "acme/vault" }, new { note = Vault }));
        _events.Add(Event("CYCLE.RESULT", new { repository = "acme/open" }, new { note = "newest" }));

        var (_, first) = await GetAsync("outsider", "/query?limit=1&includeTotal=true");
        first.Should().Contain("newest").And.NotContain(Vault);
        var page = JsonDocument.Parse(first).RootElement;
        page.GetProperty("total").ValueKind.Should().Be(JsonValueKind.Null, "the events a member can't read are not counted for them");
        var (_, second) = await GetAsync("outsider", $"/query?limit=1&cursor={page.GetProperty("nextCursor").GetInt64()}");
        second.Should().Contain(Open).And.NotContain(Vault);

        var (_, history) = await GetAsync("outsider", "/history?limit=1&offset=1");
        history.Should().Contain(Open).And.NotContain(Vault).And.Contain("\"hasMore\":false");
        (await GetAsync("outsider", "/history?limit=1")).Body.Should().Contain("\"hasMore\":true").And.Contain("\"nextOffset\":1");
    }

    [Test]
    public async Task A_member_pages_through_the_runs_they_may_read()
    {
        _runs = [.. Enumerable.Range(0, 120).Select(_ => Run(VaultRun, Vault)), Run(OpenRun, "first-run"), Run(OpenRun, "second-run")];

        var (_, first) = await GetAsync("outsider", "/runs?limit=1");
        first.Should().Contain("first-run").And.Contain("\"total\":null").And.NotContain(Vault);
        (await GetAsync("outsider", "/runs?limit=1&page=2")).Body.Should().Contain("second-run").And.NotContain("first-run");
        (await GetAsync("admin", "/runs?limit=1")).Body.Should().Contain("\"total\":122");
    }

    [Test]
    public async Task An_alert_about_a_run_the_person_may_not_read_is_not_found()
    {
        var alerts = await _db.Cp.Alerts.AsNoTracking().ToDictionaryAsync(a => a.Title, a => a.Id);
        var missing = await GetAsync("outsider", At($"/org/{{t}}/alerts/{Guid.NewGuid()}"));
        missing.Status.Should().Be(404);
        (await GetAsync("outsider", At($"/org/{{t}}/alerts/{alerts[Vault]}"))).Should().Be(missing);
        (await GetAsync("outsider", At($"/org/{{t}}/alerts/{alerts[Open]}"))).Status.Should().Be(200);
        (await GetAsync("granted", At($"/org/{{t}}/alerts/{alerts[Vault]}"))).Status.Should().Be(200);
    }

    [Test]
    public async Task Repositories_their_grants_and_their_usage_are_shown_to_people_who_may_read_them()
    {
        (await GetAsync("outsider", At("/org/{t}/repos"))).Body.Should().Contain("acme/open").And.NotContainEquivalentOf("acme/vault");
        (await GetAsync("granted", At("/org/{t}/repos"))).Body.Should().ContainEquivalentOf("acme/vault");

        (await GetAsync("outsider", At($"/org/{{t}}/repos/{VaultRepo}/grants"))).Status.Should().Be(404);
        (await GetAsync("granted", At($"/org/{{t}}/repos/{VaultRepo}/grants"))).Status.Should().Be(200);

        // The restricted repository is first: the open one still makes a list of one.
        (await GetAsync("outsider", "/usage?dimension=repo&limit=1")).Body.Should().Contain("acme/open").And.NotContain("acme/vault");
        (await GetAsync("granted", "/usage?dimension=repo&limit=1")).Body.Should().Contain("acme/vault");
        (await GetAsync("outsider", "/usage?dimension=repo")).Body.Should().Contain("\"key\":null");
    }

    [Test]
    public async Task Stored_context_is_for_people_who_may_read_its_repository()
    {
        using var engine = _app.GetTestClient();
        engine.DefaultRequestHeaders.Add("who", "engine");
        foreach (var (repository, text) in new[] { ("acme/open", Open), ("acme/vault", Vault) })
            (await engine.PostAsJsonAsync("/context", new { repository, issueNumber = 7, role = "dev", finding = text })).StatusCode.Should().Be(HttpStatusCode.OK);

        async Task<string> Query(string who)
        {
            using var client = _app.GetTestClient();
            client.DefaultRequestHeaders.Add("who", who);
            return await (await client.PostAsJsonAsync("/query-context", new { query = "text", issueNumber = 7 })).Content.ReadAsStringAsync();
        }
        (await Query("outsider")).Should().Contain(Open).And.NotContain(Vault);
        (await Query("granted")).Should().Contain(Open).And.Contain(Vault);
        (await GetAsync("outsider", "/context/7")).Body.Should().Contain(Open);
        (await GetAsync("outsider", "/context/7?repository=acme/vault")).Should().Be(await GetAsync("outsider", "/context/7?repository=acme/none"));
        (await GetAsync("admin", "/context/7?repository=acme/vault")).Body.Should().Contain(Vault);

        // Another organization's context is not this one's.
        var store = _app.Services.GetRequiredService<IContextStore>();
        (await store.GetAsync(Guid.NewGuid(), "acme/vault", 7)).Should().BeNull();
        (await store.QueryAsync(Guid.NewGuid(), null, null, "text", null, null)).Chunks.Should().BeEmpty();
    }

    [TestCase("/logs", "outsider", false)]
    [TestCase("/logs", "granted", true)]
    [TestCase("/state", "outsider", false)]
    [TestCase("/state", "granted", true)]
    public async Task A_live_stream_shows_a_member_only_frames_of_runs_they_may_read(string path, string who, bool vault)
    {
        using var client = _app.GetTestClient();
        client.DefaultRequestHeaders.Add("who", who);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var response = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, stop.Token);
        while (_bus.SubscriberCount == 0) await Task.Delay(10, stop.Token);

        async Task Publish(string type, object payload) => await _bus.PublishAsync(new EngineLifecycleEvent(type, Tenant, DateTimeOffset.UtcNow, payload));
        await Publish("workflow.running", new { instanceId = VaultRun, currentActivity = "vault-frame" });
        await Publish("task.failed", new { id = 1, error = "task-frame" });
        await Publish("workflow.running", new { instanceId = OpenRun, currentActivity = "open-frame" });

        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(stop.Token));
        var seen = "";
        while (!seen.Contains("open-frame")) seen += await reader.ReadLineAsync(stop.Token) + "\n";

        seen.Contains("vault-frame").Should().Be(vault);
        seen.Should().NotContain("task-frame", "a queued task names no repository").And.NotContain(Unnamed);
        if (path == "/logs") seen.Contains(Vault).Should().Be(vault);
    }
}
