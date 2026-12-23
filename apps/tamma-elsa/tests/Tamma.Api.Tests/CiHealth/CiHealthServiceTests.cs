using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.CiHealth;
using Tamma.Api.Services.Webhooks.Handlers;
using Tamma.Core.CiHealth;
using Tamma.Data.Entities;
using Tamma.Platforms.Abstractions;
using Tamma.Platforms.Abstractions.Models;

namespace Tamma.Api.Tests.CiHealth;

[TestFixture]
public sealed class CiHealthServiceTests
{
    private static readonly Guid Tenant = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private const string Sha = "abc1234def567";

    private sealed class FakeStore : ICiHealthStore
    {
        public List<CiHealthRecord> Records { get; } = new();
        public List<(string Type, IReadOnlyDictionary<string, object?> Data)> Appended { get; } = new();
        public List<TammaMerge> Merges { get; } = new();

        public Task<CiHealthLedger> LoadAsync(Guid tenantId, string repository, CancellationToken ct = default)
            => Task.FromResult(new CiHealthLedger(Records));

        public Task AppendAsync(Guid tenantId, string repository, string type, IReadOnlyDictionary<string, object?> data, CancellationToken ct = default)
        {
            Appended.Add((type, data));
            Records.Add(new CiHealthRecord(type, DateTime.UtcNow,
                data.TryGetValue("runId", out var r) ? r as string : null,
                data.TryGetValue("sha", out var s) ? s as string : null,
                data.TryGetValue("job", out var j) ? j as string : null,
                data.TryGetValue("jobs", out var js) ? js as IReadOnlyList<string> : null,
                Workflow: data.TryGetValue("workflow", out var w) ? w as string : null));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<TammaMerge>> RecentTammaMergesAsync(Guid tenantId, string repository, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<TammaMerge>>(Merges);

        public bool HasTammaRun { get; set; } = true;
        public Task<bool> HasTammaRunAsync(Guid tenantId, string repository, CancellationToken ct = default)
            => Task.FromResult(HasTammaRun);
    }

    private sealed class FakeStarter : ICiHealthWorkflowStarter
    {
        public List<Dictionary<string, object>> Started { get; } = new();
        public Task StartAsync(Dictionary<string, object> input, CancellationToken ct = default)
        {
            Started.Add(input);
            return Task.CompletedTask;
        }
    }

    private FakeStore _store = null!;
    private FakeStarter _starter = null!;
    private Mock<IGitPlatformClient> _client = null!;
    private Mock<IGitPlatformActionsClient> _actions = null!;
    private Mock<IGitPlatformDriver> _driver = null!;
    private CiHealthService _service = null!;

    [SetUp]
    public void SetUp()
    {
        _store = new FakeStore();
        _starter = new FakeStarter();
        _client = new Mock<IGitPlatformClient>();
        _actions = new Mock<IGitPlatformActionsClient>();
        _driver = new Mock<IGitPlatformDriver>();
        _driver.SetupGet(d => d.Client).Returns(_client.Object);
        _driver.SetupGet(d => d.Actions).Returns(_actions.Object);

        _client.Setup(c => c.GetBranchAsync("o", "r", "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<Branch>.FromOk(new Branch("main", Sha, true)));
        _client.Setup(c => c.ListIssuesAsync(It.IsAny<ListIssuesRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<Issue>>.FromOk(Array.Empty<Issue>()));
        _client.Setup(c => c.ListCommitsAsync(It.IsAny<ListCommitsRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<Commit>>.FromOk(new[] { new Commit(Sha, "Break it\nmore", "bot", DateTimeOffset.UtcNow) }));
        _actions.Setup(a => a.ListRunJobsAsync("o", "r", "100", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<WorkflowJob>>.FromOk(new[]
            {
                new WorkflowJob("1", "unit", "completed", "failure", null),
                new WorkflowJob("2", "lint", "completed", "success", null),
            }));
        _actions.Setup(a => a.GetRunLogTailAsync("o", "r", "100", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<string>.FromOk("boom"));
        _actions.Setup(a => a.RerunFailedJobsAsync("o", "r", "100", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<bool>.FromOk(true));

        _service = new CiHealthService(_store, _starter, NullLogger<CiHealthService>.Instance);
    }

    private static CiRunCompleted Run(int attempt, string conclusion) => new("o/r", "100", attempt, Sha, conclusion, "https://ci/100");

    private Task Handle(int attempt, string conclusion) =>
        _service.HandleAsync(Tenant, Run(attempt, conclusion), "main", _driver.Object);

    [Test]
    public async Task A_repository_without_a_Tamma_run_is_left_alone()
    {
        _store.HasTammaRun = false;

        await Handle(1, "failure");
        await Handle(2, "failure");

        _store.Appended.Should().BeEmpty();
        _starter.Started.Should().BeEmpty();
        _actions.VerifyNoOtherCalls();
        _client.VerifyNoOtherCalls();
    }

    [Test]
    public async Task Without_a_Tamma_run_a_green_run_changes_nothing_either()
    {
        _store.HasTammaRun = false;
        _store.Records.Add(new CiHealthRecord(CiHealthEvents.MainBroken, DateTime.UtcNow.AddHours(-2), "99", "old"));
        _store.Records.Add(new CiHealthRecord(CiHealthEvents.IssueFiled, DateTime.UtcNow.AddHours(-1), "99", "old",
            IssueNumber: 42, Kind: CiHealthEvents.KindCiBroken));

        await Handle(1, "success");

        _store.Appended.Should().BeEmpty();
        _starter.Started.Should().BeEmpty();
        _actions.VerifyNoOtherCalls();
        _client.VerifyNoOtherCalls();
    }

    [Test]
    public async Task A_Tamma_run_is_an_agent_run_dispatched_on_that_repository()
    {
        var events = new Mock<Tamma.Data.Repositories.IEventRepository>();
        events.Setup(e => e.ExistsForRepoAsync(
            Tenant, "AGENT_DISPATCH.RUN_TRIGGERED.SUCCESS", "o/r", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var store = new CiHealthStore(events.Object);

        (await store.HasTammaRunAsync(Tenant, "o/r")).Should().BeTrue();
        (await store.HasTammaRunAsync(Tenant, "o/other")).Should().BeFalse();
    }

    [Test]
    public async Task First_failure_reruns_failed_jobs_once_and_keeps_the_log_tail()
    {
        await Handle(1, "failure");
        await Handle(1, "failure"); // redelivery

        _actions.Verify(a => a.RerunFailedJobsAsync("o", "r", "100", It.IsAny<CancellationToken>()), Times.Once);
        var rerun = _store.Appended.Single(a => a.Type == CiHealthEvents.RerunRequested).Data;
        ((IEnumerable<string>)rerun["jobs"]!).Should().Equal("unit");
        rerun["logTail"].Should().Be("boom");
        _starter.Started.Should().BeEmpty();
    }

    [Test]
    public async Task Rerun_passing_records_a_flake_and_the_third_starts_one_quarantine()
    {
        _store.Records.Add(new CiHealthRecord(CiHealthEvents.FlakeRecorded, DateTime.UtcNow.AddDays(-3), "90", Job: "unit"));
        _store.Records.Add(new CiHealthRecord(CiHealthEvents.FlakeRecorded, DateTime.UtcNow.AddDays(-2), "91", Job: "unit"));

        await Handle(1, "failure");
        await Handle(2, "success");

        _store.Appended.Count(a => a.Type == CiHealthEvents.FlakeRecorded).Should().Be(1);
        _store.Appended.Count(a => a.Type == CiHealthEvents.QuarantineStarted).Should().Be(1);
        var input = _starter.Started.Single();
        input["mode"].Should().Be(CiHealthPlan.ModeQuarantine);
        input["job"].Should().Be("unit");
        input["defaultBranch"].Should().Be("main");
    }

    [Test]
    public async Task Failing_twice_sets_main_red_and_starts_the_diagnosis_once()
    {
        _store.Merges.Add(new TammaMerge(Sha, 12));

        await Handle(1, "failure");
        await Handle(2, "failure");
        await Handle(2, "failure"); // redelivery

        _store.Appended.Count(a => a.Type == CiHealthEvents.MainBroken).Should().Be(1);
        new CiHealthLedger(_store.Records).IsMainRed.Should().BeTrue();
        var input = _starter.Started.Single();
        input["mode"].Should().Be(CiHealthPlan.ModeBroken);
        input["headSha"].Should().Be(Sha);
        ((string)input["tammaMergesJson"]).Should().Contain("12");
        ((string)input["commitsJson"]).Should().Contain("Break it").And.NotContain("more");
    }

    [Test]
    public async Task Rerun_that_cannot_start_is_treated_as_failed_twice()
    {
        _actions.Setup(a => a.RerunFailedJobsAsync("o", "r", "100", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<bool>.FromError(new PlatformError.InvalidRequest("capability_unsupported", null)));

        await Handle(1, "failure");

        _store.Appended.Select(a => a.Type).Should().ContainInOrder(CiHealthEvents.RerunRequested, CiHealthEvents.MainBroken);
        _starter.Started.Should().ContainSingle();
    }

    [Test]
    public async Task Stands_down_when_a_newer_commit_is_on_main()
    {
        _client.Setup(c => c.GetBranchAsync("o", "r", "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<Branch>.FromOk(new Branch("main", "fffffff000", true)));

        await Handle(1, "failure");

        _actions.Verify(a => a.RerunFailedJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _store.Appended.Single().Type.Should().Be(CiHealthEvents.StoodDown);
    }

    [Test]
    public async Task Stands_down_when_a_person_has_a_ci_broken_issue()
    {
        _client.Setup(c => c.ListIssuesAsync(It.IsAny<ListIssuesRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<Issue>>.FromOk(new[]
            {
                new Issue("77", "main is red", null, IssueState.Open, "u", new[] { CiHealthLabels.CiBroken }),
            }));

        await Handle(1, "failure");

        _store.Appended.Single().Type.Should().Be(CiHealthEvents.StoodDown);
        _starter.Started.Should().BeEmpty();
    }

    [Test]
    public async Task Stands_down_when_a_person_reran_it()
    {
        await Handle(2, "failure");

        _store.Appended.Single().Type.Should().Be(CiHealthEvents.StoodDown);
        _actions.Verify(a => a.RerunFailedJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Green_run_clears_main_red_and_closes_tammas_ci_broken_issues()
    {
        _store.Records.Add(new CiHealthRecord(CiHealthEvents.MainBroken, DateTime.UtcNow.AddHours(-2), "99", "old"));
        _store.Records.Add(new CiHealthRecord(CiHealthEvents.IssueFiled, DateTime.UtcNow.AddHours(-1), "99", "old",
            IssueNumber: 42, Kind: CiHealthEvents.KindCiBroken));
        _client.Setup(c => c.CloseIssueAsync("o", "r", "42", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<Issue>.FromOk(new Issue("42", "t", null, IssueState.Closed, "u", Array.Empty<string>())));

        await Handle(1, "success");

        _store.Appended.Single().Type.Should().Be(CiHealthEvents.MainRecovered);
        new CiHealthLedger(_store.Records).IsMainRed.Should().BeFalse();
        _client.Verify(c => c.CloseIssueAsync("o", "r", "42", It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task A_newer_commit_during_the_rerun_does_not_stop_the_broken_main_step()
    {
        await Handle(1, "failure");
        _client.Setup(c => c.GetBranchAsync("o", "r", "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<Branch>.FromOk(new Branch("main", "fffffff000", true)));

        await Handle(2, "failure");

        _store.Appended.Select(a => a.Type).Should().Contain(CiHealthEvents.MainBroken).And.NotContain(CiHealthEvents.StoodDown);
        _starter.Started.Should().ContainSingle();
    }

    [Test]
    public async Task Another_workflow_passing_does_not_clear_main_red()
    {
        _store.Records.Add(new CiHealthRecord(CiHealthEvents.MainBroken, DateTime.UtcNow.AddHours(-1), "99", "old", Workflow: "test"));

        await _service.HandleAsync(Tenant, Run(1, "success") with { Workflow = "lint" }, "main", _driver.Object);
        _store.Appended.Should().BeEmpty();

        await _service.HandleAsync(Tenant, Run(1, "success") with { Workflow = "test" }, "main", _driver.Object);
        _store.Appended.Single().Type.Should().Be(CiHealthEvents.MainRecovered);
    }

    [Test]
    public async Task A_green_run_for_an_older_commit_leaves_main_red()
    {
        _store.Records.Add(new CiHealthRecord(CiHealthEvents.MainBroken, DateTime.UtcNow.AddHours(-1), "99", Sha));
        _client.Setup(c => c.GetBranchAsync("o", "r", "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<Branch>.FromOk(new Branch("main", "new-tip", true)));

        await Handle(1, "success");

        _store.Appended.Should().BeEmpty();
        new CiHealthLedger(_store.Records).IsMainRed.Should().BeTrue();
    }

    [Test]
    public async Task Cancelled_runs_are_ignored()
    {
        await Handle(1, "cancelled");
        _store.Appended.Should().BeEmpty();
    }
}

[TestFixture]
public sealed class CiHealthWebhookHandlerTests
{
    private static PlatformWebhookEvent Evt(string json) => new(
        PlatformKind.GitHub, "workflow_run", "completed", WebhookEventCategory.Unknown, "d1", null, "o/r",
        Guid.NewGuid(), null, ReadOnlyMemory<byte>.Empty, JsonDocument.Parse(json).RootElement);

    private const string Payload = """
        { "action": "completed",
          "workflow_run": { "id": 100, "run_attempt": 2, "head_sha": "abc", "head_branch": "main",
                            "event": "push", "conclusion": "failure", "html_url": "https://ci/100" },
          "repository": { "full_name": "o/r", "default_branch": "main" } }
        """;

    [Test]
    public void Reads_a_push_run_on_the_default_branch()
    {
        CiHealthWebhookHandler.TryParseDefaultBranchRun(Evt(Payload), out var run, out var branch).Should().BeTrue();
        branch.Should().Be("main");
        run.Should().Be(new CiRunCompleted("o/r", "100", 2, "abc", "failure", "https://ci/100"));
    }

    [TestCase("\"head_branch\": \"main\"", "\"head_branch\": \"feature\"")]
    [TestCase("\"event\": \"push\"", "\"event\": \"pull_request\"")]
    [TestCase("\"event\": \"push\"", "\"event\": \"workflow_dispatch\"")]
    [TestCase("\"conclusion\": \"failure\"", "\"conclusion\": null")]
    public void Ignores_other_runs(string from, string to)
    {
        CiHealthWebhookHandler.TryParseDefaultBranchRun(Evt(Payload.Replace(from, to)), out _, out _).Should().BeFalse();
    }

    [Test]
    public async Task Composite_runs_every_handler_even_when_one_throws()
    {
        var ran = new List<string>();
        var a = new Mock<IWebhookHandler>();
        a.Setup(h => h.HandleAsync(It.IsAny<PlatformWebhookEvent>(), It.IsAny<CancellationToken>()))
            .Callback(() => ran.Add("a")).ThrowsAsync(new InvalidOperationException("a"));
        var b = new Mock<IWebhookHandler>();
        b.Setup(h => h.HandleAsync(It.IsAny<PlatformWebhookEvent>(), It.IsAny<CancellationToken>()))
            .Callback(() => ran.Add("b")).Returns(Task.CompletedTask);

        var composite = new CompositeWebhookHandler(PlatformKind.GitHub, "workflow_run.completed", [a.Object, b.Object]);
        var act = () => composite.HandleAsync(Evt(Payload));

        await act.Should().ThrowAsync<InvalidOperationException>();
        ran.Should().Equal("a", "b");
    }
}

[TestFixture]
public sealed class CiHealthStoreTests
{
    [Test]
    public void Maps_an_event_for_the_repo_and_skips_other_repos()
    {
        var evt = new DomainEvent
        {
            Type = CiHealthEvents.IssueFiled,
            Tags = """{"repository":"O/R"}""",
            Data = """{"runId":"5","sha":"abc","issueNumber":42,"kind":"ci-broken","jobs":["unit"]}""",
            CreatedAt = DateTime.UtcNow,
        };

        var record = CiHealthStore.ToRecord(evt, "o/r");
        record!.IssueNumber.Should().Be(42);
        record.Kind.Should().Be(CiHealthEvents.KindCiBroken);
        record.Jobs.Should().Equal("unit");
        CiHealthStore.ToRecord(evt, "o/other").Should().BeNull();
    }
}
