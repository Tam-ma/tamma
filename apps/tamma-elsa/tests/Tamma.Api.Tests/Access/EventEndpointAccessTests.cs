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
    private Mock<IEventRepository> _store = null!;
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
        var memory = new Mock<IApprovalMemoryStore>();
        memory.Setup(m => m.ListAsync(Tenant, null, It.IsAny<CancellationToken>())).ReturnsAsync([new ApprovalMemoryEntry
            { Id = Guid.NewGuid(), TenantId = Tenant, ShapeKey = "k", ShapeDisplay = "remembered-shape", ActionKey = "made:up", Decision = "allow", DecidedByUserId = Guid.NewGuid() }]);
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
        services.AddSingleton(tenant.Object).AddSingleton(_repos.Object).AddSingleton(members).AddSingleton((_store = Events()).Object).AddSingleton(Runs().Object)
            .AddSingleton(_git.Object).AddSingleton(principals.Object).AddSingleton(memory.Object).AddSingleton(usage.Object).AddSingleton(resume.Object).AddSingleton(runner.Object)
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
        app.MapGet("/approval-memory", ActionAuthorizationEndpoints.ListApprovalMemory);
        app.MapPost("/cycle", EngineEndpoints.PostCycleResult);
        app.MapGet("/unread-shell", UnreadShellEndpoints.List);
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
        events.Setup(e => e.ListForReaderAsync(Tenant, It.IsAny<EventSearch>(), It.IsAny<EventReader>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, EventSearch search, EventReader _, long? before, int limit, CancellationToken _) => Newest(search.Type, before).Where(e => Of(e, search.CorrelationId)).Take(limit).ToList());
        events.Setup(e => e.QueryAgentTrailAsync(Tenant, Agent, It.IsAny<string?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<DateTimeOffset?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, Guid _, string? _, DateTimeOffset? _, DateTimeOffset? _, string? _, string? _, string? _, long? before, int limit, bool total, CancellationToken _) =>
                (Newest(null, before).Take(limit).ToList(), total ? _events.Count : null));
        events.Setup(e => e.ListByRunsAsync(Tenant, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, IReadOnlyCollection<string> ids, string[] types, CancellationToken _) => ById(ids, run =>
                _events.Where(e => types.Contains(e.Type) && Of(e, run)).ToList()));
        events.Setup(e => e.ListRunFieldsAsync(Tenant, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, IReadOnlyCollection<string> ids, string[] _, CancellationToken _) => ById(ids, run =>
                _events.Where(e => Of(e, run)).Select(e => new EventFields(e.Tags, e.Data)).ToList()));
        events.Setup(e => e.ExistsByCorrelationIdAsync(Tenant, It.IsAny<string>())).ReturnsAsync((Guid _, string run) => _events.Any(e => Of(e, run)));
        events.Setup(e => e.ListByCorrelationIdAsync(Tenant, It.IsAny<string>()))
            .ReturnsAsync((Guid _, string run) => [.. _events.Where(e => Of(e, run)), Event("AGENT.RUN.SUCCESS", new { }, new { })]);
        events.Setup(e => e.ListByCorrelationIdAsync(Tenant, It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync((Guid _, string run, int _) => (_events.Where(e => Of(e, run)).ToList(), false));
        return events;
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<T>> ById<T>(IEnumerable<string> ids, Func<string, List<T>> rowsOf) =>
        ids.Select(id => (id, Rows: rowsOf(id))).Where(r => r.Rows.Count > 0).ToDictionary(r => r.id, r => (IReadOnlyList<T>)r.Rows);

    private Mock<IWorkflowRepository> Runs()
    {
        var runs = new Mock<IWorkflowRepository>();
        runs.Setup(r => r.ListDefinitionsAsync()).ReturnsAsync([]);
        runs.Setup(r => r.GetInstanceAsync(It.IsAny<Guid>())).ReturnsAsync((Guid id) => _runs.FirstOrDefault(r => r.Id == id));
        runs.Setup(r => r.ListInstancesAsync(It.IsAny<Guid?>(), Tenant, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid? _, Guid? _, int page, int size, CancellationToken _) => (_runs.Skip((page - 1) * size).Take(size).ToList(), _runs.Count));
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
            .Concat(["/summary", "/org/{t}/summary", "/state", "/logs", "/unread-shell", "/context/7", "/usage?dimension=repo", "/org/{t}/repos", $"/org/{{t}}/repos/{VaultRepo}/grants"]);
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

    private static JsonElement Json(string body) => JsonDocument.Parse(body).RootElement;

    /// <summary>One readable event older than <paramref name="newer"/> events the outsider may not read.</summary>
    private void OneOpenEventBehind(int newer) => _events =
    [
        Event("CYCLE.RESULT", new { repository = "acme/open" }, new { note = Open }),
        .. Enumerable.Range(0, newer).Select(_ => Event("CYCLE.RESULT", new { repository = "acme/vault" }, new { note = Vault })),
    ];

    [TestCase(CallerAccess.MaxEvents - 2, true, false)]
    [TestCase(CallerAccess.MaxEvents - 1, true, false)]
    [TestCase(CallerAccess.MaxEvents, false, true)]
    [TestCase(CallerAccess.MaxEvents + 1, false, true)]
    public async Task A_members_history_says_when_the_event_limit_stopped_the_search(int newer, bool found, bool truncated)
    {
        OneOpenEventBehind(newer);

        var (_, body) = await GetAsync("outsider", "/history");

        body.Contains(Open).Should().Be(found);
        body.Should().NotContain(Vault);
        var page = Json(body);
        page.GetProperty("truncated").GetBoolean().Should().Be(truncated);
        page.GetProperty("hasMore").GetBoolean().Should().BeFalse();
        var query = Json((await GetAsync("outsider", "/query")).Body);
        query.GetProperty("hasMore").GetBoolean().Should().Be(truncated, "the event query has a cursor to go on from");
    }

    [Test]
    public async Task A_member_reads_every_event_up_to_the_limit_and_is_told_about_the_rest()
    {
        _events = [.. Enumerable.Range(0, CallerAccess.MaxEvents).Select(_ => Event("CYCLE.RESULT", new { repository = "acme/open" }, new { note = Open }))];
        var last = $"/history?limit=100&offset={CallerAccess.MaxEvents - 100}";

        var page = Json((await GetAsync("outsider", last)).Body);
        page.GetProperty("events").GetArrayLength().Should().Be(100);
        (page.GetProperty("hasMore").GetBoolean(), page.GetProperty("truncated").GetBoolean()).Should().Be((false, false));

        _events.Insert(0, Event("CYCLE.RESULT", new { repository = "acme/open" }, new { note = Open }));
        _events[0].SequenceNumber = 0;
        page = Json((await GetAsync("outsider", last)).Body);
        page.GetProperty("events").GetArrayLength().Should().Be(100);
        (page.GetProperty("hasMore").GetBoolean(), page.GetProperty("truncated").GetBoolean()).Should().Be((false, true));
    }

    [Test]
    public async Task A_very_large_history_offset_ends_the_list([Values("outsider", "admin")] string who, [Values(int.MaxValue, int.MaxValue - 10)] int offset)
    {
        var (status, body) = await GetAsync(who, $"/history?limit=200&offset={offset}");

        status.Should().Be(200, body);
        var page = Json(body);
        page.GetProperty("events").GetArrayLength().Should().Be(0);
        page.GetProperty("hasMore").GetBoolean().Should().BeFalse();
        page.GetProperty("nextOffset").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [TestCase(CallerAccess.MaxRows - 2, true, false)]
    [TestCase(CallerAccess.MaxRows - 1, true, false)]
    [TestCase(CallerAccess.MaxRows, false, true)]
    [TestCase(CallerAccess.MaxRows + 1, false, true)]
    public async Task A_members_run_list_says_when_the_row_limit_stopped_the_search(int newer, bool found, bool truncated)
    {
        // Every run has its own id. Those without events are nobody's to read.
        _runs = [.. Enumerable.Range(0, newer).Select(_ => Run(Guid.NewGuid(), Vault)), Run(OpenRun, Open)];

        var (_, body) = await GetAsync("outsider", "/runs");

        body.Contains(Open).Should().Be(found);
        body.Should().NotContain(Vault);
        Json(body).GetProperty("truncated").GetBoolean().Should().Be(truncated);
    }

    [Test]
    public async Task The_runs_of_a_page_are_looked_up_together()
    {
        var ids = Enumerable.Range(0, 250).Select(_ => Guid.NewGuid()).ToList();
        _runs = [.. ids.Select((id, i) => Run(id, $"run-{i}."))];
        // Every second run has a start record; the others have only events of their own.
        _events = [.. ids.Select((id, i) => Event(i % 2 == 0 ? "ORCHESTRATOR.WORKFLOW.DISPATCHED" : "CYCLE.RESULT",
            new { workflowInstanceId = id, repository = i % 10 < 5 ? "acme/open" : "acme/vault" }, new { }))];

        var (_, body) = await GetAsync("outsider", "/runs?limit=100&page=2");

        // 50 of each 100 are readable: the second page of 100 starts at run 200 and ends with the list.
        Json(body).GetProperty("runs").GetArrayLength().Should().Be(25);
        body.Should().Contain("run-200.").And.Contain("run-244.").And.NotContain("run-205.").And.NotContain("run-194.");
        _store.Verify(e => e.ListByRunsAsync(Tenant, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string[]>(), It.Is<CancellationToken>(t => t.CanBeCanceled)), Times.Exactly(3), "one look-up for each page, stopped with the request");
        _store.Verify(e => e.ListRunFieldsAsync(Tenant, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string[]>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
        _store.Verify(e => e.ListByTagAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task Runs_of_the_same_moment_are_each_listed_once_across_pages()
    {
        var at = DateTime.UtcNow;
        var tenant = new Mock<ITenantContext>();
        tenant.SetupGet(t => t.TenantId).Returns(Tenant);
        await using (var db = await _db.Factory.CreateAsync(Tenant))
        {
            var definition = new WorkflowDefinition { Id = Guid.NewGuid(), TenantId = Tenant, Name = "made-up" };
            db.WorkflowDefinitions.Add(definition);
            db.WorkflowInstances.AddRange(Enumerable.Range(0, 25).Select(_ =>
                new WorkflowInstance { Id = Guid.NewGuid(), DefinitionId = definition.Id, TenantId = Tenant, Status = "running", CreatedAt = at }));
            await db.SaveChangesAsync();
        }
        var runs = new WorkflowRepository(_db.Factory, tenant.Object);

        var ids = new List<Guid>();
        for (var page = 1; page <= 3; page++) ids.AddRange((await runs.ListInstancesAsync(null, Tenant, page, 10)).Instances.Select(r => r.Id));

        ids.Should().HaveCount(25).And.OnlyHaveUniqueItems().And.BeInDescendingOrder();
    }

    [TestCase("/org/{t}/alerts?limit=200", "items")]
    [TestCase("/authorizations?limit=200", "authorizations")]
    public async Task Rows_of_the_same_moment_are_each_listed_once_across_pages(string path, string list)
    {
        // 150 rows of one moment: more than one page of the search, each with its own run.
        var at = DateTime.UtcNow.AddDays(1);
        for (var i = 0; i < 150; i++)
        {
            var run = Guid.NewGuid();
            _events.Add(Event("CYCLE.RESULT", new { workflowInstanceId = run, repository = "acme/open" }, new { }));
            _db.Cp.Alerts.Add(new Alert { Id = Guid.NewGuid(), TenantId = Tenant, Title = "t", Description = "d", Severity = "warning", Status = "open", CorrelationId = run.ToString(), CreatedAt = at });
            _db.Cp.ActionAuthorizations.Add(new ActionAuthorization
            {
                Id = Guid.NewGuid(), TenantId = Tenant, CorrelationId = run.ToString(), TargetKind = "action", TargetKey = "made:up", State = "pending", RequestedAtUtc = at,
            });
        }
        await _db.Cp.SaveChangesAsync();

        var ids = Json((await GetAsync("outsider", At(path))).Body).GetProperty(list).EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ToList();

        ids.Should().HaveCount(151).And.OnlyHaveUniqueItems();
        ids.Take(150).Should().BeInDescendingOrder("the id decides between rows of one moment");
    }

    [Test]
    public async Task Without_a_run_an_alert_is_for_every_member_and_an_authorization_for_admins_and_owners()
    {
        _db.Cp.Alerts.Add(new Alert { Id = Guid.NewGuid(), TenantId = Tenant, Title = "no-run", Description = "d", Severity = "warning", Status = "open", CreatedAt = DateTime.UtcNow });
        foreach (var run in new[] { "", " " })
            _db.Cp.ActionAuthorizations.Add(new ActionAuthorization
            {
                Id = Guid.NewGuid(), TenantId = Tenant, CorrelationId = run, TargetKind = "action", TargetKey = "made:up", State = "pending", Reason = "no-run", RequestedAtUtc = DateTime.UtcNow,
            });
        await _db.Cp.SaveChangesAsync();

        (await GetAsync("outsider", At("/org/{t}/alerts"))).Body.Should().Contain("no-run");
        foreach (var member in new[] { "outsider", "granted" })
            (await GetAsync(member, "/authorizations")).Body.Should().NotContain("no-run").And.Contain(Open);
        (await GetAsync("admin", "/authorizations")).Body.Should().Contain("no-run");
    }

    [Test]
    public async Task Remembered_answers_are_for_admins_and_owners()
    {
        foreach (var member in new[] { "outsider", "granted" })
            (await GetAsync(member, "/approval-memory")).Should().Be((200, """{"entries":[]}"""));
        (await GetAsync("admin", "/approval-memory")).Body.Should().Contain("remembered-shape");
    }

    [TestCase(" acme/open ", "outsider", true)]
    [TestCase("acme/vault", "outsider", false)]
    [TestCase("acme/vault", "granted", true)]
    [TestCase(null, "granted", false)]
    [TestCase(null, "admin", true)]
    public async Task A_cycle_result_is_for_the_people_who_may_read_its_repository(string? repository, string who, bool sees)
    {
        _store.Setup(s => s.AppendAsync(It.IsAny<DomainEvent>())).Callback((DomainEvent e) => { e.SequenceNumber = ++_sequence; _events.Add(e); }).ReturnsAsync((DomainEvent e) => e);
        using var client = _app.GetTestClient();
        client.DefaultRequestHeaders.Add("who", "engine");
        (await client.PostAsJsonAsync("/cycle", new { exitReason = "made-up-reason", issueNumber = 7, repository })).StatusCode.Should().Be(HttpStatusCode.Created);

        Json(_events[^1].Tags!).TryGetProperty("repository", out var tag).Should().Be(repository is not null);
        if (repository is not null) tag.GetString().Should().Be(repository.Trim());
        (await GetAsync(who, "/cycles")).Body.Contains("made-up-reason").Should().Be(sees);
    }

    [Test]
    public async Task A_persons_own_event_is_theirs_unless_it_names_a_registered_repository_they_may_not_read()
    {
        foreach (var who in new[] { "outsider", "granted" })
        {
            _events.Add(Event("CHAT.MESSAGE.SENT", new { userId = People[who], repository = "Acme/Vault" }, new { note = $"{who}-in-tags" }));
            _events.Add(Event("CHAT.MESSAGE.SENT", new { userId = People[who] }, new { repository = "acme/vault", note = $"{who}-in-data" }));
            _events.Add(Event("CHAT.MESSAGE.SENT", new { userId = People[who], issueId = "acme/vault#7" }, new { note = $"{who}-in-issue" }));
            _events.Add(Event("CHAT.MESSAGE.SENT", new { userId = People[who], repository = "acme/unregistered" }, new { note = $"{who}-unregistered" }));
            _events.Add(Event("CHAT.MESSAGE.SENT", new { userId = People[who] }, new { note = $"{who}-plain" }));
        }

        foreach (var path in new[] { "/history", "/query" })
        {
            var outsider = (await GetAsync("outsider", path)).Body;
            outsider.Should().Contain("outsider-plain").And.Contain("outsider-unregistered").And.NotContain("granted-");
            outsider.Should().NotContain("outsider-in-");
            (await GetAsync("granted", path)).Body.Should().Contain("granted-plain").And.Contain("granted-unregistered")
                .And.Contain("granted-in-tags").And.Contain("granted-in-data").And.Contain("granted-in-issue").And.NotContain("outsider-");
        }
    }

    [Test]
    public async Task A_members_unread_shell_report_is_built_from_the_events_they_may_read()
    {
        DomainEvent Approval(string? repository, string program) => Event("RUNNER.MESSAGE.RECEIVED", new { repository }, new
        {
            type = "tool.approval", record = new { reading = new { actionId = "shell.run", parts = new[] { new { command = program, actionId = "shell.run" } } } },
        });
        _events = [Approval("acme/open", "open-tool"), Approval("acme/vault", "vault-tool"), Approval(null, "unnamed-tool")];

        async Task<(string Body, int Decisions, bool Truncated)> Report(string who)
        {
            var (status, body) = await GetAsync(who, "/unread-shell");
            status.Should().Be(200, body);
            return (body, Json(body).GetProperty("shellDecisions").GetInt32(), Json(body).GetProperty("truncated").GetBoolean());
        }

        var outsider = await Report("outsider");
        (outsider.Decisions, outsider.Truncated).Should().Be((1, false));
        outsider.Body.Should().Contain("open-tool").And.NotContain("vault-tool").And.NotContain("unnamed-tool");
        (await Report("granted")).Body.Should().Contain("vault-tool").And.NotContain("unnamed-tool");
        (await Report("admin")).Decisions.Should().Be(3);

        _events.AddRange(Enumerable.Range(0, CallerAccess.MaxEvents - 3).Select(_ => Approval("acme/vault", "vault-tool")));
        (outsider = await Report("outsider")).Truncated.Should().BeFalse("the whole window was looked through");
        outsider.Decisions.Should().Be(1);
        _events.Add(Approval("acme/vault", "vault-tool"));
        (outsider = await Report("outsider")).Truncated.Should().BeTrue();
        outsider.Decisions.Should().Be(0);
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
