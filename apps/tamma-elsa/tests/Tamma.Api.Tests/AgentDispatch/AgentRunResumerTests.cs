using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.Documents;
using Tamma.Api.Services.Actions;
using Tamma.Api.Services.AgentDispatch;
using Tamma.Api.Services.PromptStore;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.AgentDispatch;

/// <summary>
/// Story 40-3 (AC2, AC7, AC8) — <see cref="AgentRunResumer"/>: the webhook resolves the
/// durable row by <c>(installation, repo, head_branch)</c> under the principal it derives
/// from the INSTALLATION (never an ambient tenant), forwards the resume to the engine with
/// the stored name as a drift guard, and marks the row received exactly once.
/// </summary>
[TestFixture]
public class AgentRunResumerTests
{
    private const long Installation = 4242;
    private const string Repo = "acme/widgets";
    private const string Branch = "tamma/issue-7";
    private const string Session = "adl-7-task-0";

    private Mock<IAgentRunWaitRepository> _waits = null!;
    private Mock<IInstallationRepository> _installations = null!;
    private Mock<IEventRepository> _events = null!;
    private StubEngine _engine = null!;
    private Guid _tenantId;
    private Guid _userId;

    [SetUp]
    public void SetUp()
    {
        _waits = new Mock<IAgentRunWaitRepository>();
        _installations = new Mock<IInstallationRepository>();
        _events = new Mock<IEventRepository>();
        _engine = new StubEngine(HttpStatusCode.OK);
        _tenantId = Guid.NewGuid();
        _userId = Guid.NewGuid();
        _installations.Setup(i => i.GetByInstallationIdAsync(Installation))
            .ReturnsAsync(new GitHubInstallation { InstallationId = Installation, TenantId = _tenantId, AccountLogin = "acme", AccountType = "Organization" });
        _waits.Setup(w => w.TryMarkReceivedByTenantAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _waits.Setup(w => w.TryMarkReceivedByUserAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
    }

    [TearDown]
    public void TearDown() => _engine.Dispose();

    private AgentRunResumer Sut() => new(
        _waits.Object, _installations.Object,
        new StubHttpClientFactory(_engine), _events.Object, NullLogger<AgentRunResumer>.Instance);

    private AgentRunWait Row(Guid? tenantId, Guid? userId, Guid? bookmarkTenant, DateTime? dispatchedAt = null, string session = Session) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenantId,
        UserId = userId,
        Repository = Repo,
        BranchName = Branch,
        SessionId = session,
        InstallationId = Installation,
        WorkflowInstanceId = "wf-1",
        BookmarkName = LifecycleBookmarks.ForAgentRun(bookmarkTenant?.ToString(), Repo, Branch, session),
        BookmarkTenantId = bookmarkTenant,
        Status = AgentRunWaitStatus.Pending,
        DispatchedAt = dispatchedAt ?? new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc),
    };

    private static AgentRunCompletion Completion(long? installation = Installation, string? branch = Branch) => new(
        InstallationId: installation, Repository: Repo, HeadBranch: branch, WorkflowRunId: 991,
        Status: "completed", Conclusion: "success",
        WorkflowRunUrl: "https://github.com/acme/widgets/actions/runs/991",
        ArtifactsUrl: "https://api.github.com/repos/acme/widgets/actions/runs/991/artifacts",
        CreatedAt: new DateTime(2026, 11, 1, 10, 1, 0, DateTimeKind.Utc),
        UpdatedAt: new DateTime(2026, 11, 1, 10, 6, 0, DateTimeKind.Utc),
        WorkflowPath: ".github/workflows/tamma-agent.yml",
        Event: "workflow_dispatch");

    private void TenantRows(params AgentRunWait[] rows) => _waits
        .Setup(w => w.ListPendingByTenantAsync(_tenantId, Installation, Repo, Branch, It.IsAny<CancellationToken>()))
        .ReturnsAsync(rows);

    /// <summary>Story 40-3b — the wake path reaches the engine: webhook by default, poll from the reconciler.</summary>
    [TestCase(null, "webhook")]
    [TestCase("poll", "poll")]
    [TestCase("nonsense", "webhook")]
    public async Task The_wake_path_is_sent_to_the_engine(string? wakePath, string expected)
    {
        TenantRows(Row(_tenantId, null, _tenantId));
        var completion = wakePath is null ? Completion() : Completion() with { WakePath = wakePath };

        await Sut().ResumeFromWorkflowRunAsync(completion);

        _engine.Bodies.Single().GetProperty("wakePath").GetString().Should().Be(expected);
    }

    [Test]
    public async Task SaaS_resolves_the_tenant_from_the_installation_and_resumes()
    {
        var row = Row(_tenantId, null, _tenantId);
        TenantRows(row);

        var outcome = await Sut().ResumeFromWorkflowRunAsync(Completion());

        outcome.Should().Be(AgentRunResumeOutcome.Resumed);
        _engine.Calls.Should().ContainSingle();
        var body = _engine.Bodies.Single();
        body.GetProperty("tenantId").GetString().Should().Be(_tenantId.ToString());
        body.GetProperty("sessionId").GetString().Should().Be(Session);
        body.GetProperty("bookmarkName").GetString().Should().Be(row.BookmarkName);
        body.GetProperty("workflowInstanceId").GetString().Should().Be("wf-1");
        body.GetProperty("workflowRunId").GetInt64().Should().Be(991);
        body.GetProperty("conclusion").GetString().Should().Be("success");
        body.GetProperty("durationSeconds").GetInt32().Should().Be(300);
        _engine.Calls.Single().Should().Be("/elsa/api/agent-runs/resume");
        _waits.Verify(w => w.TryMarkReceivedByTenantAsync(_tenantId, row.Id, 991, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task Principal_A_payload_never_reaches_principal_B_row()
    {
        // Installation 4242 belongs to tenant A; tenant B holds a pending row on the same repo+branch.
        var tenantB = Guid.NewGuid();
        _waits.Setup(w => w.ListPendingByTenantAsync(tenantB, It.IsAny<long?>(), Repo, Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Row(tenantB, null, tenantB) });
        TenantRows();

        var outcome = await Sut().ResumeFromWorkflowRunAsync(Completion());

        outcome.Should().Be(AgentRunResumeOutcome.NoMatch);
        _engine.Calls.Should().BeEmpty();
        _waits.Verify(w => w.ListPendingByTenantAsync(tenantB, It.IsAny<long?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _waits.Verify(w => w.TryMarkReceivedByTenantAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task SaaS_without_an_installation_id_does_not_resume()
    {
        var outcome = await Sut().ResumeFromWorkflowRunAsync(Completion(installation: null));

        outcome.Should().Be(AgentRunResumeOutcome.NoMatch);
        _engine.Calls.Should().BeEmpty();
    }

    [Test]
    public async Task Unknown_installation_does_not_resume()
    {
        _installations.Setup(i => i.GetByInstallationIdAsync(Installation)).ReturnsAsync((GitHubInstallation?)null);

        var outcome = await Sut().ResumeFromWorkflowRunAsync(Completion());

        outcome.Should().Be(AgentRunResumeOutcome.NoMatch);
        _engine.Calls.Should().BeEmpty();
    }

    [Test]
    public async Task No_pending_row_is_no_match_and_redelivery_is_idempotent()
    {
        TenantRows(); // already received ⇒ not pending

        var outcome = await Sut().ResumeFromWorkflowRunAsync(Completion());

        outcome.Should().Be(AgentRunResumeOutcome.NoMatch);
        _engine.Calls.Should().BeEmpty();
    }

    [Test]
    public async Task Two_rows_resume_the_latest_dispatched_before_the_run_was_created()
    {
        var older = Row(_tenantId, null, _tenantId, new DateTime(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc), "s-old");
        var latest = Row(_tenantId, null, _tenantId, new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc), "s-new");
        var after = Row(_tenantId, null, _tenantId, new DateTime(2026, 11, 1, 10, 30, 0, DateTimeKind.Utc), "s-after");
        TenantRows(older, after, latest);

        var outcome = await Sut().ResumeFromWorkflowRunAsync(Completion());

        outcome.Should().Be(AgentRunResumeOutcome.Resumed);
        _engine.Bodies.Single().GetProperty("sessionId").GetString().Should().Be("s-new");
    }

    // Reviews and scans of several issues are dispatched on the same base branch, so the
    // branch alone no longer tells their runs apart. The run title names the session.

    [Test]
    public async Task A_run_that_names_its_session_resumes_only_that_sessions_wait()
    {
        // Two reviews dispatched seconds apart on the same ref. By dispatch time alone the
        // first run would wake the LATER wait: the wrong pull request's review.
        var first = Row(_tenantId, null, _tenantId, new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc), "adl-7-review-security-0");
        var second = Row(_tenantId, null, _tenantId, new DateTime(2026, 11, 1, 10, 0, 20, DateTimeKind.Utc), "adl-9-review-security-0");
        TenantRows(first, second);

        var outcome = await Sut().ResumeFromWorkflowRunAsync(
            Completion() with { Title = "Tamma agent — issue #7 (review) [adl-7-review-security-0]" });

        outcome.Should().Be(AgentRunResumeOutcome.Resumed);
        _engine.Bodies.Single().GetProperty("sessionId").GetString().Should().Be("adl-7-review-security-0");
        _waits.Verify(w => w.TryMarkReceivedByTenantAsync(_tenantId, first.Id, 991, It.IsAny<CancellationToken>()), Times.Once);
        _waits.Verify(w => w.TryMarkReceivedByTenantAsync(_tenantId, second.Id, It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task A_run_that_names_a_session_with_no_pending_wait_resumes_nothing()
    {
        TenantRows(Row(_tenantId, null, _tenantId, session: "adl-9-review-security-0"));

        var outcome = await Sut().ResumeFromWorkflowRunAsync(
            Completion() with { Title = "Tamma agent — issue #7 (review) [adl-7-review-security-0]" });

        outcome.Should().Be(AgentRunResumeOutcome.NoMatch, "another issue's run must never wake this wait");
        _engine.Bodies.Should().BeEmpty();
    }

    [Test]
    public async Task A_run_with_no_session_in_its_title_keeps_the_dispatch_time_pick()
    {
        var row = Row(_tenantId, null, _tenantId);
        TenantRows(row);

        var outcome = await Sut().ResumeFromWorkflowRunAsync(Completion() with { Title = "Tamma agent — issue #7 (implement)" });

        outcome.Should().Be(AgentRunResumeOutcome.Resumed, "an older runner's title names no session");
    }

    [TestCase("Tamma agent — issue #7 (review) [adl-7-review-security-0]", "adl-7-review-security-0")]
    [TestCase("x [a] [adl-7-scan-0]  ", "adl-7-scan-0")]
    [TestCase("Tamma agent — issue #7 (implement)", null)]
    [TestCase("[adl-7-scan-0] trailing text", null)]
    [TestCase("ends with []", null)]
    [TestCase("", null)]
    [TestCase(null, null)]
    public void The_session_is_the_trailing_bracket_of_the_run_title(string? title, string? expected)
        => AgentRunTitle.SessionOf(title).Should().Be(expected);

    [Test]
    public async Task Genuinely_ambiguous_match_logs_and_skips()
    {
        var at = new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc);
        TenantRows(Row(_tenantId, null, _tenantId, at, "s-1"), Row(_tenantId, null, _tenantId, at, "s-2"));

        var outcome = await Sut().ResumeFromWorkflowRunAsync(Completion());

        outcome.Should().Be(AgentRunResumeOutcome.Ambiguous);
        _engine.Calls.Should().BeEmpty("never a wrong resume");
    }

    [Test]
    public async Task Stored_name_drift_is_refused_before_any_engine_call()
    {
        var row = Row(_tenantId, null, _tenantId);
        row.BookmarkName = LifecycleBookmarks.ForAgentRun(Guid.NewGuid().ToString(), Repo, Branch, Session);
        TenantRows(row);

        var outcome = await Sut().ResumeFromWorkflowRunAsync(Completion());

        outcome.Should().Be(AgentRunResumeOutcome.Refused);
        _engine.Calls.Should().BeEmpty();
        _waits.Verify(w => w.TryMarkReceivedByTenantAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestCase(HttpStatusCode.Accepted, AgentRunResumeOutcome.Buffered, true)]
    [TestCase(HttpStatusCode.NotFound, AgentRunResumeOutcome.AlreadyResumed, true)]
    [TestCase(HttpStatusCode.Conflict, AgentRunResumeOutcome.Refused, false)]
    [TestCase(HttpStatusCode.ServiceUnavailable, AgentRunResumeOutcome.EngineError, false)]
    public async Task Engine_status_maps_to_outcome_and_row_state(HttpStatusCode status, AgentRunResumeOutcome expected, bool marked)
    {
        _engine.Status = status;
        var row = Row(_tenantId, null, _tenantId);
        TenantRows(row);

        var outcome = await Sut().ResumeFromWorkflowRunAsync(Completion());

        outcome.Should().Be(expected);
        _waits.Verify(w => w.TryMarkReceivedByTenantAsync(_tenantId, row.Id, 991, It.IsAny<CancellationToken>()),
            marked ? Times.Once() : Times.Never());
    }

    [Test]
    public async Task A_wake_after_which_the_engine_waits_again_keeps_the_row_pending()
    {
        // A late copy of a stopped run (or a provider switch) wakes the wait, and the
        // engine arms it again under the same name: the row must stay pending, or the run
        // the wait now expects would find no row to resume.
        _engine.Status = HttpStatusCode.OK;
        _engine.Body = "{\"resumed\":true,\"waiting\":true}";
        var row = Row(_tenantId, null, _tenantId);
        TenantRows(row);

        var outcome = await Sut().ResumeFromWorkflowRunAsync(Completion());

        outcome.Should().Be(AgentRunResumeOutcome.Resumed);
        _waits.Verify(w => w.TryMarkReceivedByTenantAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestCase("{\"resumed\":true,\"waiting\":false}")]
    [TestCase("{}")]
    [TestCase("not json")]
    public async Task A_wake_that_ends_the_wait_marks_the_row_received(string body)
    {
        _engine.Status = HttpStatusCode.OK;
        _engine.Body = body;
        var row = Row(_tenantId, null, _tenantId);
        TenantRows(row);

        var outcome = await Sut().ResumeFromWorkflowRunAsync(Completion());

        outcome.Should().Be(AgentRunResumeOutcome.Resumed);
        _waits.Verify(w => w.TryMarkReceivedByTenantAsync(_tenantId, row.Id, 991, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task Lost_received_CAS_is_already_resumed()
    {
        TenantRows(Row(_tenantId, null, _tenantId));
        _waits.Setup(w => w.TryMarkReceivedByTenantAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var outcome = await Sut().ResumeFromWorkflowRunAsync(Completion());

        outcome.Should().Be(AgentRunResumeOutcome.AlreadyResumed);
    }

    [Test]
    public async Task Missing_head_branch_is_no_match()
    {
        var outcome = await Sut().ResumeFromWorkflowRunAsync(Completion(branch: null));

        outcome.Should().Be(AgentRunResumeOutcome.NoMatch);
    }

    // ── Only the agent's own run resumes the wait ──

    private static AgentRunCompletion Webhook(
        string path = ".github/workflows/tamma-agent.yml", string evt = "workflow_dispatch", DateTime? createdAt = null)
        => Completion() with
        {
            WorkflowPath = path,
            Event = evt,
            CreatedAt = createdAt ?? new DateTime(2026, 11, 1, 10, 1, 0, DateTimeKind.Utc),
        };

    [Test]
    public async Task The_repos_own_CI_finishing_on_the_agent_branch_is_no_match_and_leaves_the_row_pending()
    {
        // The agent's push triggers the repo's normal CI on the same branch; that run finishing
        // first must not be taken as the agent's result.
        var row = Row(_tenantId, null, _tenantId);
        TenantRows(row);

        var outcome = await Sut().ResumeFromWorkflowRunAsync(Webhook(".github/workflows/ci.yml", "push"));

        outcome.Should().Be(AgentRunResumeOutcome.NoMatch);
        _engine.Calls.Should().BeEmpty();
        _waits.Verify(w => w.TryMarkReceivedByTenantAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task The_runner_file_run_by_something_other_than_a_dispatch_is_no_match()
    {
        TenantRows(Row(_tenantId, null, _tenantId));

        var outcome = await Sut().ResumeFromWorkflowRunAsync(Webhook(evt: "push"));

        outcome.Should().Be(AgentRunResumeOutcome.NoMatch, "Tamma only ever starts the runner by workflow_dispatch");
        _engine.Calls.Should().BeEmpty();
    }

    [Test]
    public async Task A_webhook_without_a_workflow_path_is_no_match()
    {
        TenantRows(Row(_tenantId, null, _tenantId));

        var outcome = await Sut().ResumeFromWorkflowRunAsync(Webhook(path: ""));

        outcome.Should().Be(AgentRunResumeOutcome.NoMatch);
        _engine.Calls.Should().BeEmpty();
    }

    [TestCase("webhook", null, "workflow_dispatch")]
    [TestCase("webhook", ".github/workflows/tamma-agent.yml", null)]
    [TestCase("poll", null, "workflow_dispatch")]
    [TestCase("poll", ".github/workflows/tamma-agent.yml", null)]
    [TestCase("poll", null, null)]
    public async Task A_completion_missing_the_workflow_path_or_event_is_no_match(string wakePath, string? path, string? evt)
    {
        // No path means "not identified", never "trusted" — on every wake path.
        TenantRows(Row(_tenantId, null, _tenantId));

        var outcome = await Sut().ResumeFromWorkflowRunAsync(
            Completion() with { WakePath = wakePath, WorkflowPath = path, Event = evt });

        outcome.Should().Be(AgentRunResumeOutcome.NoMatch);
        _engine.Calls.Should().BeEmpty();
    }

    [Test]
    public async Task The_agent_runner_dispatch_run_resumes()
    {
        var row = Row(_tenantId, null, _tenantId);
        TenantRows(row);

        var outcome = await Sut().ResumeFromWorkflowRunAsync(Webhook());

        outcome.Should().Be(AgentRunResumeOutcome.Resumed);
        _waits.Verify(w => w.TryMarkReceivedByTenantAsync(_tenantId, row.Id, 991, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task The_workflow_file_stored_on_the_row_is_the_one_matched()
    {
        var row = Row(_tenantId, null, _tenantId);
        row.WorkflowFile = "custom-agent.yml";
        TenantRows(row);

        (await Sut().ResumeFromWorkflowRunAsync(Webhook()))
            .Should().Be(AgentRunResumeOutcome.NoMatch, "the row was dispatched with custom-agent.yml");
        (await Sut().ResumeFromWorkflowRunAsync(Webhook(".github/workflows/custom-agent.yml")))
            .Should().Be(AgentRunResumeOutcome.Resumed);
    }

    [Test]
    public async Task A_single_row_dispatched_after_the_run_was_created_is_no_match()
    {
        // Dispatched 10:00; the run was created 09:50 — it cannot be this dispatch's run.
        TenantRows(Row(_tenantId, null, _tenantId));

        var webhook = await Sut().ResumeFromWorkflowRunAsync(
            Webhook(createdAt: new DateTime(2026, 11, 1, 9, 50, 0, DateTimeKind.Utc)));
        var poll = await Sut().ResumeFromWorkflowRunAsync(Completion() with
        {
            CreatedAt = new DateTime(2026, 11, 1, 9, 50, 0, DateTimeKind.Utc),
            WakePath = "poll",
        });

        webhook.Should().Be(AgentRunResumeOutcome.NoMatch);
        poll.Should().Be(AgentRunResumeOutcome.NoMatch, "the reconciler's discovery is held to the same guard");
        _engine.Calls.Should().BeEmpty();
    }

    [Test]
    public async Task A_run_created_within_the_clock_skew_allowance_still_resumes()
    {
        TenantRows(Row(_tenantId, null, _tenantId));

        var outcome = await Sut().ResumeFromWorkflowRunAsync(
            Webhook(createdAt: new DateTime(2026, 11, 1, 9, 59, 30, DateTimeKind.Utc)));

        outcome.Should().Be(AgentRunResumeOutcome.Resumed);
    }

    [Test]
    public async Task The_run_created_at_is_sent_to_the_engine()
    {
        TenantRows(Row(_tenantId, null, _tenantId));

        await Sut().ResumeFromWorkflowRunAsync(Webhook());

        _engine.Bodies.Single().GetProperty("runCreatedAt").GetDateTime()
            .Should().Be(new DateTime(2026, 11, 1, 10, 1, 0, DateTimeKind.Utc));
    }

    // ── doubles ──

    internal sealed class StubEngine(HttpStatusCode status) : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = status;
        public string Body { get; set; } = "{}";
        public List<string> Calls { get; } = new();
        public List<JsonElement> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add(request.RequestUri!.AbsolutePath);
            var json = await request.Content!.ReadAsStringAsync(ct);
            Bodies.Add(JsonDocument.Parse(json).RootElement.Clone());
            return new HttpResponseMessage(Status) { Content = new StringContent(Body, Encoding.UTF8, "application/json") };
        }
    }

    internal sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            BaseAddress = new Uri("http://engine.test"),
        };
    }
}
