using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.Documents;
using Tamma.Api.Endpoints;
using Tamma.Api.Services;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Diagnostics;
using Tamma.Api.Services.Diagnostics.Models;
using Tamma.Api.Services.Documents;
using Tamma.Api.Services.Orchestrator;
using Tamma.Api.Services.Orchestrator.Tools;
using Tamma.Api.Services.StatusAnswer;
using Tamma.Api.Tests.Documents;
using Tamma.Api.Tests.Orchestrator;
using Tamma.Core.Documents.Channels;
using Tamma.Core.StatusAnswer;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Access;

/// <summary>
/// Who may read a document, through every endpoint, every Orchestrator tool, a status answer and a chat.
/// The organization has one restricted repository, saved as <c>Acme/Vault</c>, and one open one. The
/// documents, events and runs name it in another case. The real <see cref="TaskAudienceResolver"/> decides.
/// </summary>
[TestFixture]
public sealed partial class DocumentAccessTests
{
    private const string Restricted = "acme/VAULT#7";
    private const string Secret = "made-up vault text";
    private const string NoRepository = "TAM-42";

    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Outsider = Guid.NewGuid();
    private static readonly Guid Granted = Guid.NewGuid();
    private static readonly Guid Admin = Guid.NewGuid();
    private static readonly Guid Session = Guid.NewGuid();
    private static readonly Guid UnnamedSession = Guid.NewGuid();
    private const string Escalation = "esc-1";

    private static readonly string[] Readers = ["granted", "admin"];
    private static readonly string[] Endpoints = ["document", "lineage", "latest", "task-graph", "decision", "escalation", "source"];

    /// <summary>What a model may put in repoKey: nothing, the right name, another case, another repository.</summary>
    private static readonly string?[] RepoKeys = [null, "Acme/Vault", "acme/vault", "acme/open"];

    private OrchestratorTestHarness.Rig _rig = null!;
    private Mock<IRepoAccessRepository> _repos = null!;
    private Mock<IDiagnosticsService> _diagnostics = null!;
    private TaskAudienceResolver _resolver = null!;
    private UserRepoScopeCache _scopes = null!;
    private bool _grantIsRevoked;
    private List<DomainEvent> _events = null!;
    private List<DocumentInstance> _documents = null!;
    private DocumentInstance _document = null!;
    private DocumentInstance _unnamed = null!;

    private static Guid Person(string who) => who switch { "granted" => Granted, "admin" => Admin, _ => Outsider };

    [SetUp]
    public void SetUp()
    {
        var vault = new RegisteredRepo { Id = Guid.NewGuid(), TenantId = Tenant, RepoFullName = "Acme/Vault", Visibility = "restricted" };
        var open = new RegisteredRepo { Id = Guid.NewGuid(), TenantId = Tenant, RepoFullName = "acme/open", Visibility = "tenant" };
        _repos = new Mock<IRepoAccessRepository>();
        _repos.Setup(r => r.GetUserRepoScopeAsync(Tenant, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, Guid user, CancellationToken _) => new UserRepoScopeSnapshotData(
                [vault, open], user == Granted && !_grantIsRevoked ? [new RepoGrantEntry(vault.Id, RepoAccessLevels.Read)] : []));
        var members = new Mock<ITenantMembershipRepository>();
        members.Setup(m => m.GetRoleAsync(Tenant, It.IsAny<Guid>())).ReturnsAsync((Guid _, Guid user) =>
            user == Admin ? "admin" : user == Outsider || user == Granted ? "member" : null);
        members.Setup(m => m.ListAllByTenantAsync(Tenant)).ReturnsAsync(
            [Member(Outsider, "member"), Member(Granted, "member"), Member(Admin, "admin")]);
        _repos.Setup(r => r.ListByNameAsync(Tenant, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, string name, CancellationToken _) => new[] { vault, open }.Where(r => r.RepoFullName.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList());
        _repos.Setup(r => r.GetRepoAudienceAsync(Tenant, vault.Id, It.IsAny<CancellationToken>())).ReturnsAsync([new UserGrantEntry(Granted, RepoAccessLevels.Read)]);
        _grantIsRevoked = false;
        _scopes = new UserRepoScopeCache(TimeProvider.System);
        _resolver = new TaskAudienceResolver(_repos.Object, members.Object, _scopes);

        _rig = new OrchestratorTestHarness.Rig(tenantId: Tenant);
        _rig.AudienceResolver.Setup(a => a.CanSeeAsync(It.IsAny<Guid>(), It.IsAny<TaskRef>()))
            .Returns((Guid user, TaskRef task) => _resolver.CanSeeAsync(user, task));
        _rig.RepoAccess.Setup(a => a.GetEffectiveAccessLevelAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns((Guid user, Guid tenant, Guid? id, string? name, CancellationToken ct) =>
                _resolver.GetEffectiveAccessLevelAsync(user, tenant, id, name, ct));

        _rig.RepoAccess.Setup(a => a.GetReadScopeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>())).Returns((Guid user, Guid tenant, CancellationToken ct) => _resolver.GetReadScopeAsync(user, tenant, ct));

        _document = Document(Restricted);
        _unnamed = Document(NoRepository);
        _unnamed.Repository = "";
        _documents = [_document, _unnamed, Document($"{Restricted}#task-creation", $$"""{"tasks":[{"id":"A","title":"{{Secret}}"}]}""")];
        _rig.Documents.Setup(d => d.GetByIdAsync(Tenant, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, Guid id, CancellationToken _) => _documents.FirstOrDefault(d => d.Id == id));
        _rig.Documents.Setup(d => d.ListByIssueAsync(Tenant, It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, string issue, string? _, CancellationToken _) => _documents.Where(d => d.IssueId == issue).ToList());
        _rig.Documents.Setup(d => d.GetLatestAcceptedAsync(Tenant, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, string issue, CancellationToken _) => _documents.Where(d => d.IssueId == issue).ToList());

        _sequence = 0;
        _events =
        [
            Started("wf-vault", "acme/VAULT"),
            Started("wf-open", "acme/open"),
            Event("DOCUMENT.ACCEPTED", new { issueId = Restricted, correlationId = "wf-vault" }, new { note = Secret }),
            Event("DOCUMENT.ACCEPTED", new { issueId = "acme/open#1", correlationId = "wf-open" }, new { note = "open text" }),
            Event("DOCUMENT.ACCEPTED", new { }, new { note = "unnamed text" }),
            Event("DOCUMENT.ACCEPTED", new { userId = Admin }, new { note = "the admin's own text" }),
            Event(ApprovalEvents.Requested, new { sessionId = Session, issueId = Restricted, documentId = _document.Id }, new { }),
            Event(ApprovalEvents.Requested, new { sessionId = UnnamedSession, issueId = NoRepository, documentId = _unnamed.Id }, new { }),
            Event(ApprovalEvents.EscalationTriggered, new { escalationId = Escalation, issueId = Restricted }, new { }),
        ];
        _rig.Events.Setup(e => e.QueryEventsAsync(
                Tenant, It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<DateTimeOffset?>(),
                It.IsAny<DateTimeOffset?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<bool>()))
            .ReturnsAsync((Guid _, string? type, bool prefix, string? correlation, string? _, DateTimeOffset? _, DateTimeOffset? _, long? before, int limit, bool _) =>
                (_events.Where(e => (type is null || (prefix ? e.Type.StartsWith(type) : e.Type == type))
                        && (correlation is null || e.Tags.Contains($"\"correlationId\":\"{correlation}\""))
                        && (before is null || e.SequenceNumber < before))
                    .OrderByDescending(e => e.SequenceNumber).Take(limit).ToList(), (int?)null));
        // What the database query answers: the asked-for fields of every event of the run.
        _rig.Events.Setup(e => e.ListRunFieldsAsync(Tenant, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, IReadOnlyCollection<string> runs, string[] fields, CancellationToken _) => runs.ToDictionary(run => run, run => (IReadOnlyList<EventFields>)_events
                .Where(e => e.Tags.Contains($"\"correlationId\":\"{run}\"") || e.Tags.Contains($"\"workflowInstanceId\":\"{run}\""))
                .Select(e => new EventFields(Only(e.Tags, fields), Only(e.Data, fields))).Distinct().ToList()));
        _rig.Events.Setup(e => e.QueryAsync(It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<int>()))
            .ReturnsAsync((Guid? _, string? type, int? _, int _) => _events.Where(e => e.Type == type).ToList());

        _rig.Elsa.Setup(e => e.GetWorkflowStatusAsync(It.IsAny<string>()))
            .ReturnsAsync((string id) => new WorkflowStatus { InstanceId = id, Status = "Running", CurrentActivity = Secret });
        _diagnostics = new Mock<IDiagnosticsService>();
        _diagnostics.Setup(d => d.QueryAsync(It.IsAny<DiagnosticsFilter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(([new ProviderDiagnostic { ProviderKey = "made-up", ErrorMessage = "provider text" }], 1));
    }

    private static string Only(string json, string[] fields) => JsonSerializer.Serialize(
        JsonDocument.Parse(json).RootElement.EnumerateObject().Where(p => fields.Contains(p.Name)).ToDictionary(p => p.Name, p => p.Value));

    private DomainEvent Event(string type, object tags, object data) => new()
    {
        Id = Guid.NewGuid(), Type = type, TenantId = Tenant, Tags = JsonSerializer.Serialize(tags), Data = JsonSerializer.Serialize(data),
        CreatedAt = DateTime.UtcNow, SequenceNumber = Interlocked.Increment(ref _sequence),
    };
    private long _sequence;

    /// <summary>The record of a run's own start.</summary>
    private DomainEvent Started(string run, string repository) =>
        Event(OrchestratorEvents.WorkflowDispatched, new { workflowInstanceId = run }, new { workflowInstanceId = run, workflowName = "made-up", repository });

    private static TenantMembership Member(Guid user, string role) => new() { TenantId = Tenant, UserId = user, Role = role };

    private static DocumentInstance Document(string issueId, string? body = null) =>
        DocumentTestData.Row(Guid.NewGuid(), issueId, "plan", "accepted", 1, body ?? $$"""{"tasks":[{"id":"A","description":"{{Secret}}","files":["src/a.cs"],"testing":"unit tests"}]}""", Tenant);

    private void BreakTheCheck() => _repos.Setup(r => r.GetUserRepoScopeAsync(Tenant, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
        .ThrowsAsync(new InvalidOperationException("made-up database error"));

    // ── endpoints ──────────────────────────────────────────────────────────

    private static ClaimsPrincipal Signed(Guid user) => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.ToString())], "test"));
    private static readonly ClaimsPrincipal Engine = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "engine"), new Claim("scope", "service")], "test"));

    /// <summary>Calls the endpoint for the restricted document, or for one that does not exist.</summary>
    private Task<(int Status, string Body)> CallAsync(string endpoint, ClaimsPrincipal caller, bool exists = true) => endpoint switch
    {
        "document" => SendAsync(DocumentEndpoints.GetDocument, caller, new() { ["documentId"] = exists ? _document.Id : Guid.NewGuid() }),
        "lineage" => SendAsync(DocumentEndpoints.GetIssueLineage, caller, new() { ["issueId"] = exists ? "acme%2FVAULT#7" : "acme/VAULT#8" }),
        "latest" => SendAsync(DocumentEndpoints.GetLatestAccepted, caller, new() { ["issueId"] = exists ? "acme%2FVAULT#7" : "acme/VAULT#8" }),
        "task-graph" => SendAsync(TaskGraphEndpoints.GetForIssue, caller, [], $"?repository=acme/VAULT&issueNumber={(exists ? 7 : 8)}"),
        "decision" => SendAsync(DocumentDecisionEndpoints.ResumeDecision, caller, new() { ["sessionId"] = exists ? Session : Guid.NewGuid() },
            body: """{"kind":"request-revision","notes":"n"}"""),
        "escalation" => SendAsync(DocumentDecisionEndpoints.ResolveEscalation, caller, new() { ["escalationId"] = exists ? Escalation : "esc-none" },
            body: """{"disposition":"resolved"}"""),
        "source" => SendAsync(ChatEndpoints.GetSource, caller, new() { ["kind"] = "document", ["id"] = exists ? _document.Id : Guid.NewGuid() }),
        _ => throw new ArgumentOutOfRangeException(nameof(endpoint)),
    };

    private async Task<(int Status, string Body)> SendAsync(
        Delegate handler, ClaimsPrincipal caller, Dictionary<string, object> route, string query = "", string? body = null)
    {
        var tenant = new Mock<ITenantContext>();
        tenant.SetupGet(t => t.TenantId).Returns(Tenant);
        var collection = new ServiceCollection().AddLogging()
            .AddSingleton(tenant.Object)
            .AddSingleton(_rig.Documents.Object).AddSingleton(_rig.Events.Object).AddSingleton(_rig.Elsa.Object)
            .AddSingleton<ITaskAudienceResolver>(_resolver).AddSingleton<IRepoAccessEvaluator>(_resolver)
            .AddSingleton<DocumentAccess>()
            .AddSingleton(new EscalationDispositionService(_rig.Events.Object))
            .AddSingleton<IStatusAnswerSourceGatherer>(Gatherer());
        await using var services = collection.BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services, User = caller };
        foreach (var (key, value) in route) http.Request.RouteValues[key] = value.ToString();
        http.Request.QueryString = new QueryString(query);
        if (body is not null)
        {
            http.Request.Method = "POST";
            http.Request.ContentType = "application/json";
            http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            http.Request.ContentLength = body.Length;
            http.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>(new HasBody());
        }
        using var response = new MemoryStream();
        http.Response.Body = response;
        var run = RequestDelegateFactory.Create(handler, new RequestDelegateFactoryOptions
        {
            ServiceProvider = services, RouteParameterNames = route.Keys, ThrowOnBadRequest = true,
        }).RequestDelegate;
        await run(http);
        return (http.Response.StatusCode, Encoding.UTF8.GetString(response.ToArray()));
    }

    private sealed class HasBody : Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    private LiveStatusAnswerSourceGatherer Gatherer() => new(
        _rig.Events.Object, _rig.Elsa.Object, _rig.Documents.Object, _rig.Platforms.Object,
        NullLogger<LiveStatusAnswerSourceGatherer>.Instance, repoAccess: _resolver, audience: _resolver);

    [TestCaseSource(nameof(Endpoints))]
    public async Task A_member_without_access_gets_the_answer_for_a_document_that_does_not_exist(string endpoint)
    {
        var hidden = await CallAsync(endpoint, Signed(Outsider));
        var missing = await CallAsync(endpoint, Signed(Outsider), exists: false);

        hidden.Status.Should().Be(missing.Status);
        // An issue without documents answers with its own id, which the caller sent.
        hidden.Body.Should().Be(missing.Body.Replace("#8", "#7").Replace("\\u00238", "\\u00237")).And.NotContain(Secret);
        _rig.ResumeCalls.Should().BeEmpty();
        _rig.EmittedEvents.Should().BeEmpty();
    }

    [Test]
    public async Task A_member_with_access_an_admin_and_the_engine_still_get_it(
        [ValueSource(nameof(Endpoints))] string endpoint, [Values("granted", "admin", "engine")] string who)
    {
        if (endpoint == "source" && who == "engine") Assert.Pass("A source page is opened by a person.");

        var (status, body) = await CallAsync(endpoint, who == "engine" ? Engine : Signed(Person(who)));

        status.Should().Be(200, body);
        if (endpoint is "document" or "lineage" or "latest") body.Should().Contain(Secret);
        if (endpoint == "decision") _rig.ResumeCalls.Should().ContainSingle();
        if (endpoint == "escalation") _rig.EmittedEvents.Should().ContainSingle(e => e.Type == ApprovalEvents.EscalationResolved);
    }

    [TestCaseSource(nameof(Endpoints))]
    public async Task A_check_that_fails_is_a_503_and_nothing_is_read_or_decided(string endpoint)
    {
        BreakTheCheck();

        var (status, body) = await CallAsync(endpoint, Signed(Granted));

        status.Should().Be(503);
        body.Should().Contain("access_check_failed").And.NotContain("made-up");
        _rig.ResumeCalls.Should().BeEmpty();
        _rig.EmittedEvents.Should().BeEmpty();
    }

    [Test]
    public async Task A_document_with_no_repository_is_open_to_the_members_only()
    {
        Task<(int Status, string Body)> Get(Guid user) =>
            SendAsync(DocumentEndpoints.GetDocument, Signed(user), new() { ["documentId"] = _unnamed.Id });
        (await Get(Outsider)).Status.Should().Be(200);
        (await Get(Guid.NewGuid())).Status.Should().Be(404);

        // Its own event names the repository when its issue id does not.
        var evt = Event("DOCUMENT.PRODUCED.SUCCESS", new { repository = "ACME/vault" }, new { });
        _rig.Events.Setup(e => e.GetByIdAsync(evt.Id)).ReturnsAsync(evt);
        _unnamed.CorrelatingEventId = evt.Id;
        _unnamed.Repository = null;
        (await Get(Outsider)).Status.Should().Be(404);
        (await Get(Granted)).Status.Should().Be(200);
    }

    // ── the Orchestrator's tools ───────────────────────────────────────────

    private Task<Tamma.Activities.LlmCall.Models.ToolExecutionResult> ToolAsync(string tool, object arguments, Guid? person) =>
        OrchestratorToolCatalog.Build(
            new OrchestratorToolContext(Tenant, null, person, null, $"chat:{Guid.NewGuid():D}", AllowWriteVerbs: true),
            new OrchestratorToolDependencies(
                _rig.Events.Object, _rig.Elsa.Object, _rig.Documents.Object, _rig.Platforms.Object,
                new Tamma.Api.Services.AcceptanceRules.GetAcceptanceRulesToolFactory(_rig.RulesResolver.Object),
                _diagnostics.Object, _rig.AudienceResolver.Object, _rig.RepoAccess.Object))
            .ExecuteAsync("c1", tool, JsonSerializer.Serialize(arguments));

    private async Task<string> ReadAsync(string tool, object arguments, Guid? person) => (await ToolAsync(tool, arguments, person)).Output;

    [TestCaseSource(nameof(RepoKeys))]
    public async Task The_document_tools_use_the_documents_own_repository_whatever_the_model_names(string? repoKey)
    {
        var get = await ToolAsync("document_get", new { documentId = _document.Id, repoKey }, Outsider);
        get.Success.Should().BeFalse();
        get.Output.Should().Be($"Document '{_document.Id}' not found in tenant scope.");

        (await ReadAsync("document_lineage", new { issueId = Restricted, repoKey }, Outsider))
            .Should().Be((await ReadAsync("document_lineage", new { issueId = "acme/VAULT#8", repoKey }, Outsider)).Replace("#8", "#7").Replace("\\u00238", "\\u00237"));

        foreach (var reader in new Guid?[] { Granted, Admin, null })
        {
            (await ReadAsync("document_get", new { documentId = _document.Id, repoKey }, reader)).Should().Contain(Secret);
            (await ReadAsync("document_lineage", new { issueId = Restricted, repoKey }, reader)).Should().Contain(Secret);
        }
        (await ReadAsync("document_get", new { documentId = _unnamed.Id, repoKey }, Outsider)).Should().Contain(Secret, "it has no repository");
    }

    [TestCase("event_store_query")]
    [TestCase("log_search")]
    public async Task The_event_tools_give_a_person_only_the_events_they_may_read(string tool)
    {
        var arguments = new { type = "DOCUMENT.", typePrefix = "DOCUMENT." };
        var outsider = await ReadAsync(tool, arguments, Outsider);
        outsider.Should().Contain("open text").And.NotContain(Secret).And.NotContain("VAULT").And.NotContain("unnamed text").And.NotContain("own text")
            .And.NotContain("provider text");
        (await ReadAsync(tool, arguments, Granted)).Should().Contain(Secret).And.Contain("open text").And.NotContain("unnamed text");
        (await ReadAsync(tool, arguments, Admin)).Should().Contain(Secret).And.Contain("unnamed text").And.Contain("own text");
        (await ReadAsync(tool, arguments, null)).Should().Contain(Secret).And.Contain("unnamed text", "the Orchestrator itself");
    }

    [Test]
    public async Task Events_a_person_may_not_read_do_not_hide_older_ones_they_may()
    {
        for (var i = 0; i < 150; i++) _events.Add(Event("DOCUMENT.ACCEPTED", new { issueId = Restricted }, new { note = Secret }));

        (await ReadAsync("event_store_query", new { type = "DOCUMENT.", limit = 5 }, Outsider)).Should().Contain("open text").And.NotContain(Secret);
    }

    [Test]
    public async Task A_run_is_inspected_only_by_people_who_may_read_its_repository()
    {
        Task<Tamma.Activities.LlmCall.Models.ToolExecutionResult> Inspect(string run, Guid? person) =>
            ToolAsync("workflow_control", new { verb = "inspect", instanceId = run }, person);

        (await Inspect("wf-vault", Outsider)).Output.Should().Be("Workflow run 'wf-vault' not found in tenant scope.");
        (await Inspect("wf-none", Admin)).Output.Should().Be("Workflow run 'wf-none' not found in tenant scope.", "no event of this organization names it");
        (await Inspect("wf-vault", Granted)).Success.Should().BeTrue();
        (await Inspect("wf-vault", Admin)).Success.Should().BeTrue();
        (await Inspect("wf-open", Outsider)).Success.Should().BeTrue();
        (await Inspect("wf-none", null)).Success.Should().BeTrue("the Orchestrator itself");

        // Right after a person starts one from chat, only the start names it.
        _events.Add(Event("CHAT.WORKFLOW.INITIATED", new { userId = Outsider, workflowInstanceId = "wf-new" }, new { workflowInstanceId = "wf-new", repo = "acme/open" }));
        (await Inspect("wf-new", Outsider)).Success.Should().BeTrue();
    }

    [TestCaseSource(nameof(RepoKeys))]
    public async Task A_chat_decision_uses_the_stored_requests_repository_whatever_the_model_names(string? repo)
    {
        Task<Tamma.Activities.LlmCall.Models.ToolExecutionResult> Decide(Guid session, Guid person) =>
            ToolAsync("workflow_control", new { verb = "resume", sessionId = session, decisionKind = "request-revision", notes = "n", repo }, person);

        var hidden = await Decide(Session, Outsider);
        hidden.Success.Should().BeFalse();
        hidden.Output.Should().Be((await Decide(Guid.NewGuid(), Outsider)).Output);
        _rig.ResumeCalls.Should().BeEmpty();

        (await Decide(Session, Granted)).Success.Should().BeTrue();
        (await Decide(Session, Admin)).Success.Should().BeTrue();
        (await Decide(UnnamedSession, Outsider)).Success.Should().BeTrue("the document has no repository");
        _rig.ResumeCalls.Should().HaveCount(3);
    }

    [TestCase("git_read")]
    [TestCase("issue_read")]
    public async Task Git_and_issue_reads_compare_the_name_without_case_and_need_a_check(string tool)
    {
        (await ToolAsync(tool, new { owner = "ACME", repo = "vault", path = "a.md", operation = "branches" }, Outsider)).Output.Should().Contain("Access denied");

        var unchecked_ = await OrchestratorToolCatalog.Build(
                new OrchestratorToolContext(Tenant, null, Granted, null, "chat:x"),
                new OrchestratorToolDependencies(
                    _rig.Events.Object, _rig.Elsa.Object, _rig.Documents.Object, _rig.Platforms.Object,
                    new Tamma.Api.Services.AcceptanceRules.GetAcceptanceRulesToolFactory(_rig.RulesResolver.Object)))
            .ExecuteAsync("c1", tool, """{"owner":"acme","repo":"open","path":"a.md","operation":"branches"}""");
        unchecked_.Output.Should().Contain("Access denied", "a person's access could not be checked");
    }

    [Test]
    public async Task A_tool_whose_check_fails_reads_nothing()
    {
        BreakTheCheck();
        foreach (var (tool, arguments) in new (string, object)[]
                 {
                     ("document_get", new { documentId = _document.Id }), ("document_lineage", new { issueId = Restricted }),
                     ("event_store_query", new { }), ("log_search", new { }), ("workflow_control", new { verb = "inspect", instanceId = "wf-vault" }),
                 })
        {
            var result = await ToolAsync(tool, arguments, Granted);
            result.Success.Should().BeFalse(tool);
            result.Output.Should().Contain("could not be checked").And.NotContain(Secret).And.NotContain("made-up database error");
        }
    }

    // ── chat and status answers ────────────────────────────────────────────

    [TestCase("outsider", false)]
    [TestCase("granted", true)]
    [TestCase("admin", true)]
    public async Task A_chat_gives_the_model_only_what_the_person_may_read(string who, bool readable)
    {
        await _rig.Instance.StartOrRehydrateAsync();
        _rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn("ok", ToolCalls:
        [
            new("document_get", $$"""{"documentId":"{{_document.Id}}"}"""),
            new("document_lineage", $$"""{"issueId":"{{Restricted}}"}"""),
            new("event_store_query", """{"type":"DOCUMENT."}"""),
        ]));

        await _rig.Instance.HandleConversationAsync(
            Person(who), new AgentConversationMessage(Guid.NewGuid(), Person(who), "user->agent", "Read me the plan."));

        // The first message a chat gets is the recent events.
        var opening = string.Join("\n", _rig.Runner.RecordedRequests.Single().Messages.Select(m => m.Content));
        opening.Should().Contain("open text");
        opening.Contains(Secret).Should().Be(readable);
        foreach (var result in _rig.Runner.ExecutedToolResults) result.Output.Contains(Secret).Should().Be(readable, result.ToolName);
    }

    [TestCase("outsider", "acme/open", 0)]
    [TestCase("outsider", "acme/vault", 0)]
    [TestCase("granted", "acme/vault", 1)]
    [TestCase("admin", "acme/vault", 1)]
    public async Task A_status_answer_lists_only_the_documents_the_person_may_read(string who, string repository, int count)
    {
        var classification = StatusAnswerFlowSelector.Classify("what is the status?") with { IssueId = Restricted, Repository = repository };
        var (sources, _) = await Gatherer().GatherAsync(
            Guid.NewGuid(), new StatusAnswerRequest(Tenant, Person(who), Guid.NewGuid(), "what is the status?"), classification,
            [StatusSourceKind.DecisionBoard], attempt: 1);
        sources.Count(s => s.SourceId.StartsWith("document:")).Should().Be(count);
    }

    [TestCase("acme/shop#12", "acme/shop")]
    [TestCase("acme/shop#12#task-creation", "acme/shop")]
    [TestCase("acme/shop:scan:Fix the build", "acme/shop")]
    [TestCase("group/team/shop#3", "group/team/shop")]
    [TestCase("techdebt:acme/shop#12", "acme/shop")]
    [TestCase("acme/shop@0a1b2c@diff", "acme/shop")]
    [TestCase("git.example.com|acme/shop#12", "acme/shop")]
    [TestCase("backlog:acme-shop:q1", null)]
    [TestCase("TAM-42", null)]
    [TestCase("#12", null)]
    [TestCase("mentorship:a/b", null)]
    [TestCase(null, null)]
    public void The_repository_in_an_issue_id(string? issueId, string? repository) =>
        RepositoryNames.InIssue(issueId).Should().Be(repository);
}
