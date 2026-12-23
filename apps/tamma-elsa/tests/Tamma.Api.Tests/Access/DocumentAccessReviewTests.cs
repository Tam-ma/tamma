using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Tamma.Activities.Documents;
using Tamma.Api.Endpoints;
using Tamma.Api.Hubs;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Channels;
using Tamma.Api.Services.Chat;
using Tamma.Api.Services.Orchestrator;
using Tamma.Api.Services.Tasks;
using Tamma.Api.Tests.Documents;
using Tamma.Api.Tests.Orchestrator;
using Tamma.Core.Documents.Channels;
using Tamma.Core.Documents.Policy;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Access;

/// <summary>What an event, a run, a task or a reference says about a repository, and what follows when it can't be told.</summary>
public sealed partial class DocumentAccessTests
{
    private Task<(int Status, string Body)> GetAsync(DocumentInstance document, Guid user) =>
        SendAsync(DocumentEndpoints.GetDocument, Signed(user), new() { ["documentId"] = document.Id });

    /// <summary>A saved document whose issue id names no repository, and the event it was saved with.</summary>
    private DocumentInstance WithEvent(DomainEvent? evt, string issueId = "TAM-77")
    {
        var document = Document(issueId);
        document.CorrelatingEventId = evt?.Id ?? Guid.NewGuid();
        if (evt is not null) _rig.Events.Setup(e => e.GetByIdAsync(evt.Id)).ReturnsAsync(evt);
        _documents.Add(document);
        return document;
    }

    // ── known, none, can't tell ────────────────────────────────────────────

    [TestCase("missing")]
    [TestCase("not json")]
    [TestCase("[]")]
    [TestCase("""{"repository":"vault"}""")]
    public async Task When_the_event_cannot_say_which_repository_only_admins_read_the_document(string tags)
    {
        var evt = Event("DOCUMENT.ACCEPTED", new { }, new { });
        evt.Tags = tags;
        var document = WithEvent(tags == "missing" ? null : evt);

        (await GetAsync(document, Outsider)).Status.Should().Be(404);
        (await GetAsync(document, Granted)).Status.Should().Be(404);
        (await GetAsync(document, Admin)).Status.Should().Be(200);
    }

    [Test]
    public async Task An_event_that_names_two_repositories_needs_access_to_both()
    {
        var document = WithEvent(Event("DOCUMENT.ACCEPTED", new { repository = "acme/open" }, new { repo = "acme/vault" }));

        (await GetAsync(document, Outsider)).Status.Should().Be(404);
        (await GetAsync(document, Granted)).Status.Should().Be(200);
    }

    [Test]
    public async Task A_decision_needs_the_stored_document()
    {
        var session = Guid.NewGuid();
        _events.Add(Event(ApprovalEvents.Requested, new { sessionId = session, issueId = NoRepository, documentId = Guid.NewGuid() }, new { }));

        foreach (var person in new[] { Outsider, Admin })
        {
            var (status, _) = await SendAsync(DocumentDecisionEndpoints.ResumeDecision, Signed(person), new() { ["sessionId"] = session },
                body: """{"kind":"request-revision","notes":"n"}""");
            status.Should().Be(404);
            (await ToolAsync("workflow_control", new { verb = "resume", sessionId = session, decisionKind = "reject", reason = "n" }, person))
                .Success.Should().BeFalse();
        }
        _rig.ResumeCalls.Should().BeEmpty();
    }

    /// <summary>An id a workflow makes from the repository's name, which can't be read back from it.</summary>
    [TestCase("backlog:acme-vault:q1", "acme/vault", false, true)]
    [TestCase("roadmap:acme-vault:q1", "https://github.com/acme/vault.git", false, true)]
    [TestCase("backlog:acme-vault:q1", null, false, false)]
    [TestCase("sprint:acme-vault:q1", "vault", false, false)]
    [TestCase("backlog:_:q1", "", true, true)]
    [TestCase("TAM-90", null, false, false)]
    [TestCase("TAM-90", "", true, true)]
    public async Task A_document_of_a_generated_id_follows_the_repository_saved_with_it(
        string issueId, string? repository, bool outsiderReads, bool grantedReads)
    {
        var document = Document(issueId);
        document.Repository = repository;
        _documents.Add(document);

        (await GetAsync(document, Outsider)).Status.Should().Be(outsiderReads ? 200 : 404);
        (await GetAsync(document, Granted)).Status.Should().Be(grantedReads ? 200 : 404);
        (await GetAsync(document, Admin)).Status.Should().Be(200);
    }

    // ── the task inbox and its notifications ───────────────────────────────

    private ServiceProvider TaskServices(IChannelOutboxRepository outbox) => new ServiceCollection().AddLogging()
        .AddSingleton(_rig.Documents.Object).AddSingleton(_rig.Events.Object).AddSingleton<ITaskAudienceResolver>(_resolver)
        .AddSingleton<DocumentAccess>().AddSingleton(outbox)
        .AddSingleton(new Mock<IHubContext<OrchestratorChannelHub, IOrchestratorChannelClient>> { DefaultValue = DefaultValue.Mock }.Object)
        .AddSingleton(new Mock<IHubContext<UserChannelHub, IUserChannelClient>> { DefaultValue = DefaultValue.Mock }.Object)
        .BuildServiceProvider();

    [Test]
    public async Task A_task_is_in_the_inbox_only_of_people_who_may_read_its_document()
    {
        var document = WithEvent(Event("DOCUMENT.ACCEPTED", new { repository = "acme/vault" }, new { }));
        var session = Guid.NewGuid();
        // The outsider started the run: that does not open a document of a repository they may not read.
        _events.Add(Event(ApprovalEvents.Requested, new { sessionId = session, issueId = document.IssueId, documentId = document.Id, initiatedBy = Outsider }, new { }));
        _events.Add(Event(TaskEvents.Assigned, new { sessionId = session, issueId = document.IssueId, documentId = document.Id }, new { roleWire = "member" }));
        await using var services = TaskServices(new Mock<IChannelOutboxRepository>().Object);
        var inbox = ActivatorUtilities.CreateInstance<TaskInboxProjection>(services);

        (await inbox.ListForUserAsync(Tenant, Outsider)).Should().BeEmpty();
        (await inbox.GetForUserAsync(Tenant, Outsider, session)).Should().BeNull();
        (await inbox.ListForUserAsync(Tenant, Granted)).Should().ContainSingle();
        (await inbox.GetForUserAsync(Tenant, Admin, session)).Should().NotBeNull();
    }

    [Test]
    public async Task A_task_notification_goes_only_to_people_who_may_read_its_document()
    {
        var document = WithEvent(Event("DOCUMENT.ACCEPTED", new { repository = "acme/vault" }, new { }));
        var sent = new List<Guid?>();
        var outbox = new Mock<IChannelOutboxRepository>();
        outbox.Setup(o => o.EnqueueOnceAsync(It.IsAny<ChannelOutboxMessage>(), It.IsAny<CancellationToken>()))
            .Callback((ChannelOutboxMessage m, CancellationToken _) => sent.Add(m.RecipientUserId))
            .ReturnsAsync((ChannelOutboxMessage m, CancellationToken _) => new ChannelOutboxEnqueueResult(m, Created: true));
        await using var services = TaskServices(outbox.Object);

        await ActivatorUtilities.CreateInstance<ChannelOutboxService>(services).EnqueueAsync(new ChannelEnvelope(
            Guid.NewGuid(), Tenant, ChannelAudience.User, null,
            new TaskAssigned(Guid.NewGuid(), Guid.NewGuid(), "member", "repo-access", "plan", document.Id, document.IssueId, 70, null), DateTimeOffset.UtcNow));

        sent.Should().BeEquivalentTo(new Guid?[] { Granted, Admin });
    }

    // ── a chat after access changes ────────────────────────────────────────

    private Task ChatAsync(Guid person, string text) => _rig.Instance.HandleConversationAsync(
        person, new AgentConversationMessage(Guid.NewGuid(), person, "user->agent", text));

    [Test]
    public async Task A_chat_forgets_what_it_read_when_the_persons_access_changes()
    {
        await _rig.Instance.StartOrRehydrateAsync();
        ScriptedTurnRunner.ScriptedTurn Read() => new("ok", ToolCalls: [new("document_get", $$"""{"documentId":"{{_document.Id}}"}""")]);
        _rig.Runner.Enqueue(Read());
        _rig.Runner.Enqueue(Read());
        _rig.Runner.Enqueue(Read());

        await ChatAsync(Granted, "first message");
        await ChatAsync(Granted, "second message");
        string Sent(int turn) => string.Join("\n", _rig.Runner.RecordedRequests[turn].Messages.Select(m => m.Content));
        Sent(1).Should().Contain(Secret).And.Contain("first message", "nothing changed, so the session goes on");

        _grantIsRevoked = true;
        _scopes.InvalidateTenant(Tenant);
        await ChatAsync(Granted, "third message");

        Sent(2).Should().NotContain(Secret).And.Contain("open text").And.Contain("third message");
        _rig.Runner.ExecutedToolResults[^1].Success.Should().BeFalse();
    }

    // ── runs ───────────────────────────────────────────────────────────────

    [Test]
    public async Task A_run_belongs_to_the_repository_of_its_own_start_however_old()
    {
        _events.Add(Event("DOCUMENT.ACCEPTED", new { issueId = "acme/open#2", correlationId = "wf-vault" }, new { }));
        for (var i = 0; i < 250; i++)
            _events.Add(Event("AGENT.STEP.SUCCESS", new { repository = "acme/open", correlationId = "wf-vault" }, new { }));
        for (var i = 0; i < 250; i++) _events.Add(Started($"wf-other-{i}", "acme/open"));

        Task<(int Status, string Body)> Page(string run, Guid person) =>
            SendAsync(ChatEndpoints.GetSource, Signed(person), new() { ["kind"] = "run", ["id"] = run });
        (await ToolAsync("workflow_control", new { verb = "inspect", instanceId = "wf-vault" }, Outsider)).Success.Should().BeFalse();
        (await Page("wf-vault", Outsider)).Status.Should().Be(404);
        (await ToolAsync("workflow_control", new { verb = "inspect", instanceId = "wf-vault" }, Granted)).Success.Should().BeTrue();
        (await Page("wf-vault", Granted)).Status.Should().Be(200);
    }

    /// <summary>A run started by a GitHub event, a schedule or the main loop has no start record.</summary>
    [TestCase("loop", false, true)]
    [TestCase("open", true, true)]
    [TestCase("oldest names the vault", false, true)]
    [TestCase("names none", false, false)]
    [TestCase("one can't be told", false, false)]
    public async Task A_run_without_a_start_record_follows_every_repository_its_events_name(string which, bool outsiderReads, bool grantedReads)
    {
        void Add(object tags, object data) => _events.Add(Event("AGENT.STEP.SUCCESS", tags, data));
        const string Run = "wf-loop";
        switch (which)
        {
            case "loop":
                Add(new { workflowInstanceId = Run, issueId = "Acme/Vault#7" }, new { });
                Add(new { workflowInstanceId = Run }, new { step = 1 });
                break;
            case "open":
                Add(new { workflowInstanceId = Run }, new { repository = "acme/open" });
                break;
            case "oldest names the vault":
                Add(new { correlationId = Run }, new { repository = "acme/vault" });
                for (var i = 0; i < 250; i++) Add(new { workflowInstanceId = Run, repository = "acme/open" }, new { });
                break;
            case "names none":
                Add(new { workflowInstanceId = Run }, new { });
                break;
            default:
                Add(new { workflowInstanceId = Run, repository = "acme/open" }, new { });
                Add(new { workflowInstanceId = Run, issueId = "backlog:acme-vault:q1" }, new { });
                break;
        }

        foreach (var (person, allowed) in new[] { (Outsider, outsiderReads), (Granted, grantedReads), (Admin, true) })
        {
            (await ToolAsync("workflow_control", new { verb = "inspect", instanceId = Run }, person)).Success.Should().Be(allowed);
            (await SendAsync(ChatEndpoints.GetSource, Signed(person), new() { ["kind"] = "run", ["id"] = Run })).Status.Should().Be(allowed ? 200 : 404);
        }
        (await ToolAsync("workflow_control", new { verb = "inspect", instanceId = "wf-nobody-knows" }, Admin)).Success.Should().BeFalse();
    }

    [Test]
    public async Task A_start_is_recorded_with_the_repository_that_was_authorized()
    {
        _rig.Elsa.Setup(e => e.StartWorkflowAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>())).ReturnsAsync("wf-started");
        var deps = new Tamma.Api.Services.Orchestrator.Tools.OrchestratorToolDependencies(
            _rig.Events.Object, _rig.Elsa.Object, _rig.Documents.Object, _rig.Platforms.Object,
            new Tamma.Api.Services.AcceptanceRules.GetAcceptanceRulesToolFactory(_rig.RulesResolver.Object), RepoAuthorizer: _rig.RepoAuthorizer.Object);
        // The tool reads "repo"; the same name in another case is not what was authorized.
        var result = await Tamma.Api.Services.Orchestrator.Tools.OrchestratorToolCatalog
            .Build(new(Tenant, null, null, null, "c", AllowWriteVerbs: true), deps)
            .ExecuteAsync("c1", "workflow_control", """{"verb":"dispatch","workflowName":"single-issue-cycle","Repo":"acme/open","repo":"acme/vault","input":{"issueNumber":7}}""");

        result.Success.Should().BeTrue(result.Output);
        _rig.RepoAuthorizer.Verify(a => a.AuthorizeAsync(Tenant, "acme/vault", It.IsAny<CancellationToken>()));
        var record = _rig.EmittedEvents.Single(e => e.Type == OrchestratorEvents.WorkflowDispatched);
        JsonDocument.Parse(record.Data).RootElement.GetProperty("repository").GetString().Should().Be("acme/vault");
    }

    [Test]
    public async Task A_handoff_shows_a_run_only_to_people_who_may_read_the_run()
    {
        // The run was started in the vault; a later record names another repository.
        _events.Add(Event(ChatEvents.WorkflowInitiated, new { userId = Admin, workflowInstanceId = "wf-moved" }, new { workflowInstanceId = "wf-moved", repo = "acme/vault" }));
        _events.Add(Started("wf-moved", "acme/open"));
        await _rig.Instance.StartOrRehydrateAsync();
        for (var i = 0; i < 3; i++) _rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn("ok"));
        await ChatAsync(Admin, "hello");
        _rig.ConfigService.Setup(c => c.ResolveForTenantAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedOrchestratorConfig(OrchestratorAgentDefaults.Config with { Model = "made-up-next" }, "tenant", 2, DateTimeOffset.UtcNow));

        await ChatAsync(Outsider, "hello");
        await ChatAsync(Granted, "hello");

        string Sent(int turn) => _rig.Runner.RecordedRequests[turn].Messages.Single(m => m.Content!.StartsWith("[Handoff]")).Content!;
        Sent(1).Should().Contain("wf-open").And.NotContain("wf-moved").And.NotContain("wf-vault");
        Sent(2).Should().Contain("wf-open").And.Contain("wf-moved").And.Contain("wf-vault");
    }

    // ── what a readable answer may not say ─────────────────────────────────

    [Test]
    public async Task A_readable_document_does_not_name_the_hidden_ones_it_refers_to()
    {
        var plan = Document("acme/open#1");
        (plan.ParentDocumentId, plan.SupersedesDocumentId) = (_document.Id, _documents[2].Id);
        var review = Document("acme/open#1", DocumentTestData.ValidReviewBody(_document.Id));
        review.DocumentType = "review";
        _documents.AddRange([plan, review]);

        foreach (var (person, named) in new[] { (Outsider, false), (Granted, true) })
        {
            var answers = new[]
            {
                (await SendAsync(DocumentEndpoints.GetIssueLineage, Signed(person), new() { ["issueId"] = "acme/open#1" })).Body,
                (await SendAsync(DocumentEndpoints.GetLatestAccepted, Signed(person), new() { ["issueId"] = "acme/open#1" })).Body,
                (await GetAsync(plan, person)).Body + (await GetAsync(review, person)).Body,
                await ReadAsync("document_lineage", new { issueId = "acme/open#1" }, person),
                await ReadAsync("document_get", new { documentId = plan.Id }, person) + await ReadAsync("document_get", new { documentId = review.Id }, person),
            };
            foreach (var answer in answers)
            {
                answer.Should().Contain(plan.Id.ToString()).And.Contain(review.Id.ToString());
                answer.Contains(_document.Id.ToString()).Should().Be(named, answer);
                answer.Contains(_documents[2].Id.ToString()).Should().Be(named, answer);
            }
        }
    }

    [TestCase("event_store_query")]
    [TestCase("log_search")]
    public async Task A_search_goes_on_past_any_number_of_events_the_person_may_not_read(string tool)
    {
        for (var i = 0; i < 1200; i++) _events.Add(Event("DOCUMENT.ACCEPTED", new { issueId = Restricted }, new { note = Secret }));

        (await ReadAsync(tool, new { type = "DOCUMENT.", typePrefix = "DOCUMENT.", limit = 5 }, Outsider)).Should().Contain("open text").And.NotContain(Secret);
    }

    [Test]
    public async Task Credentials_in_events_do_not_reach_the_model()
    {
        const string key = "Bearer made-up-token-0123456789abcdef";
        _events.Add(Event("DOCUMENT.ACCEPTED", new { issueId = "acme/open#1", header = key }, new { note = key }));
        _diagnostics.Setup(d => d.QueryAsync(It.IsAny<Tamma.Api.Services.Diagnostics.Models.DiagnosticsFilter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(([new ProviderDiagnostic { ProviderKey = "made-up", ErrorMessage = $"refused: {key}" }], 1));

        foreach (var tool in new[] { "event_store_query", "log_search" })
            (await ReadAsync(tool, new { type = "DOCUMENT.", typePrefix = "DOCUMENT." }, null)).Should().Contain("Bearer").And.NotContain("made-up-token");
        await _rig.Instance.StartOrRehydrateAsync();
        string.Join("\n", _rig.Instance.Session.Snapshot().Select(m => m.Content)).Should().Contain("Bearer").And.NotContain("made-up-token");
    }

    [Test]
    public async Task A_tool_that_fails_says_so_in_fixed_words()
    {
        const string cause = "made-up host db-7 refused";
        var error = new InvalidOperationException(cause);
        _rig.Documents.Setup(d => d.GetByIdAsync(Tenant, It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ThrowsAsync(error);
        _rig.Documents.Setup(d => d.ListByIssueAsync(Tenant, It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ThrowsAsync(error);
        _rig.Events.Setup(e => e.QueryEventsAsync(
            It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<DateTimeOffset?>(),
            It.IsAny<DateTimeOffset?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<bool>())).ThrowsAsync(error);
        _rig.Elsa.Setup(e => e.GetWorkflowStatusAsync(It.IsAny<string>())).ThrowsAsync(error);
        _rig.Platforms.Setup(p => p.ResolveForTenantAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ThrowsAsync(error);

        foreach (var (tool, arguments) in new (string, object)[]
                 {
                     ("document_get", new { documentId = _document.Id }), ("document_lineage", new { issueId = Restricted }),
                     ("event_store_query", new { }), ("log_search", new { }), ("workflow_control", new { verb = "inspect", instanceId = "wf" }),
                     ("git_read", new { owner = "acme", repo = "open", operation = "branches" }), ("issue_read", new { owner = "acme", repo = "open", issueNumber = 1 }),
                 })
        {
            var result = await ToolAsync(tool, arguments, null);
            result.Success.Should().BeFalse(tool);
            result.Output.Should().NotContain(cause, tool).And.NotBeNullOrWhiteSpace();
        }
    }

    [Test]
    public async Task An_event_is_looked_up_once_for_a_request()
    {
        var evt = Event("DOCUMENT.ACCEPTED", new { repository = "acme/vault" }, new { });
        WithEvent(evt);
        WithEvent(evt);

        await SendAsync(DocumentEndpoints.GetIssueLineage, Signed(Granted), new() { ["issueId"] = "TAM-77" });

        _rig.Events.Verify(e => e.GetByIdAsync(evt.Id), Times.Once);
    }
}
