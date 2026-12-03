using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.State;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.AgentDispatch.Models;
using Tamma.Activities.Core;
using Tamma.Activities.Documents;
using Tamma.Activities.Testing;
using Tamma.ElsaServer.Endpoints;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// The <c>testing-pipeline</c> run on Elsa's runtime: the REAL workflow, the REAL CI wait and
/// <see cref="WaitForAgentRunActivity"/> suspending on their bookmarks, CI results delivered the
/// way the API's poller delivers them (conclusion and head commit only, unless a test adds
/// numbers), the auto-fix run delivered through the REAL <see cref="AgentRunResumeEndpoint"/>,
/// and Tamma.Api played by a scripted handler.
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(ElsaRuntimeHarness.Category)]
public class TestingPipelineExecutionTests
{
    private static readonly Guid Tenant = Guid.Parse("7e577e57-7e57-7e57-7e57-7e577e577e57");
    private const string Repo = "acme/widgets";
    private const string Branch = "tamma/issue-42";
    private const int Issue = 42;
    private const string BaseSha = "1111111111111111111111111111111111111111";
    private const string FixSha = "2222222222222222222222222222222222222222";
    private const string FixSha2 = "3333333333333333333333333333333333333333";

    private const string GoodReceipt =
        """{"fixed":true,"summary":"fixed the lint errors","masking":[],"checks":[""" +
        """{"check":"fix_issues","status":"done","commands":["npm run lint -- --fix"],"evidence":"3 errors fixed in src/a.js"},""" +
        """{"check":"error_handling","status":"not_applicable","commands":[],"evidence":"formatting only"},""" +
        """{"check":"logging","status":"not_applicable","commands":[],"evidence":"formatting only"},""" +
        """{"check":"tests","status":"not_applicable","commands":[],"evidence":"no behaviour changed"},""" +
        """{"check":"rerun_checks","status":"done","commands":["npm run lint","npm test"],"evidence":"0 lint errors, 12 tests pass"}]}""";

    private World _world = null!;

    [SetUp]
    public void SetUp() => _world = new World();

    // ── CI's conclusion is the baseline; missing numbers are not 0 ──────────

    [Test]
    public async Task A_green_run_that_reports_only_its_conclusion_passes_and_says_what_was_not_reported()
    {
        await using var host = await HostAsync();
        var id = await StartAsync(host);
        await DeliverCiAsync(host, id, ciIndex: 0, headSha: BaseSha);
        var output = await OutputAsync(host, id);

        output["passed"].Should().Be(true, "coverage, lint and security CI did not report are not 0");
        output["escalated"].Should().Be(false);
        output["ciConclusion"].Should().Be("success");
        _world.Fixes.Should().BeEmpty("nothing reported failed, so nothing is fixed");
        var report = JsonDocument.Parse(output["qualityReport"].ToString()!).RootElement;
        report.GetProperty("NotReported").EnumerateArray().Select(e => e.GetString())
            .Should().Equal("coverage", "lint", "security");
        report.GetProperty("Coverage").GetProperty("Reported").GetBoolean().Should().BeFalse();
        _world.EventBodies().Should().Contain(TestingEvents.GatePassed).And.Contain("\"notReported\":\"coverage,lint,security\"");
    }

    [Test]
    public async Task A_red_run_fails_even_with_nothing_else_reported()
    {
        await using var host = await HostAsync();
        var id = await StartAsync(host);
        await DeliverCiAsync(host, id, ciIndex: 0, headSha: BaseSha, conclusion: "failure");
        var output = await OutputAsync(host, id);

        output["passed"].Should().Be(false, "CI's own failure is the baseline");
        output["ciConclusion"].Should().Be("failure");
    }

    [Test]
    public async Task Reported_coverage_below_the_bar_fails_a_green_run_with_gate_failed()
    {
        await using var host = await HostAsync();
        var id = await StartAsync(host);
        // Skill level 3 needs 75%; 70% is a warning-level gap, so it takes the pass path's checks.
        await DeliverCiAsync(host, id, ciIndex: 0, headSha: BaseSha, extra: new() { ["CoveragePercentage"] = 70.0 });
        var output = await OutputAsync(host, id);

        output["passed"].Should().Be(false, "a number CI reported and that misses the bar fails the gate");
        output["escalated"].Should().Be(false);
        output["escalationReason"].Should().Be(TestingEvents.ReasonQualityGateFailed);
        _world.EventBodies().Should().Contain(TestingEvents.GateFailed).And.NotContain(TestingEvents.GatePassed);
    }

    // ── The auto-fix commits on the branch and CI re-runs on that commit ─────

    [Test]
    public async Task Reported_lint_errors_are_fixed_by_a_runner_commit_and_CI_on_that_commit_passes()
    {
        await using var host = await HostAsync();
        var id = await StartAsync(host);
        await DeliverCiAsync(host, id, ciIndex: 0, headSha: BaseSha, extra: new() { ["LintErrors"] = 3 });
        await DeliverFixAsync(host);
        await DeliverCiAsync(host, id, ciIndex: 1, headSha: FixSha, extra: new() { ["LintErrors"] = 0 });
        var output = await OutputAsync(host, id);

        output["passed"].Should().Be(true);
        output["fixCommitSha"].Should().Be(FixSha);
        output["headSha"].Should().Be(FixSha);

        var fix = _world.Fixes.Single();
        fix.Task.Should().Be("fix");
        fix.Role.Should().Be("developer");
        fix.Action.Should().Be("implement-fix");
        fix.BranchName.Should().Be(Branch);
        fix.IssueNumber.Should().Be(Issue);
        using (var plan = JsonDocument.Parse(fix.PlanJson))
        {
            plan.RootElement.GetProperty("kind").GetString().Should().Be("quality-fix");
            plan.RootElement.GetProperty("issues").EnumerateArray()
                .Should().Contain(i => i.GetProperty("category").GetString() == "Lint");
        }

        var events = _world.EventBodies();
        events.Should().Contain(TestingEvents.AutofixCommitted).And.Contain(FixSha).And.Contain(TestingEvents.GatePassed);
        _world.Triggers.Should().Be(2, "CI is triggered again after the fix");
        _world.EventTypes().Count(t => t == TestingEvents.CiTriggeredSuccess).Should().Be(2);
    }

    [Test]
    public async Task A_fix_run_that_commits_nothing_escalates_and_never_re_runs_CI()
    {
        _world.FixCommit = "";
        await using var host = await HostAsync();
        var id = await StartAsync(host);
        await DeliverCiAsync(host, id, ciIndex: 0, headSha: BaseSha, extra: new() { ["LintErrors"] = 3 });
        await DeliverFixAsync(host);
        var output = await OutputAsync(host, id);

        output["passed"].Should().Be(false, "an auto-fix with no commit is a failure, never a pass");
        output["escalated"].Should().Be(true);
        output["escalationReason"].Should().Be("fix-no-commit");
        _world.Triggers.Should().Be(1);
        _world.EventBodies().Should().Contain(TestingEvents.AutofixRejected).And.NotContain(TestingEvents.AutofixCommitted);
    }

    [Test]
    public async Task A_fix_receipt_without_the_rerun_evidence_is_rejected()
    {
        _world.FixReceipt = GoodReceipt.Replace("\"rerun_checks\",\"status\":\"done\"", "\"rerun_checks\",\"status\":\"unavailable\"");
        await using var host = await HostAsync();
        var id = await StartAsync(host);
        await DeliverCiAsync(host, id, ciIndex: 0, headSha: BaseSha, extra: new() { ["LintErrors"] = 3 });
        await DeliverFixAsync(host);
        var output = await OutputAsync(host, id);

        output["passed"].Should().Be(false);
        output["escalationReason"].Should().Be("fix-evidence-missing");
        _world.Triggers.Should().Be(1);
    }

    [Test]
    public async Task A_failed_fix_run_escalates()
    {
        _world.FixRunOk = false;
        await using var host = await HostAsync();
        var id = await StartAsync(host);
        await DeliverCiAsync(host, id, ciIndex: 0, headSha: BaseSha, extra: new() { ["LintErrors"] = 3 });
        await DeliverFixAsync(host);
        var output = await OutputAsync(host, id);

        output["passed"].Should().Be(false);
        output["escalationReason"].Should().Be("fix-run-failed");
    }

    [Test]
    public async Task A_green_CI_run_on_another_commit_does_not_verify_the_fix()
    {
        await using var host = await HostAsync();
        var id = await StartAsync(host);
        await DeliverCiAsync(host, id, ciIndex: 0, headSha: BaseSha, extra: new() { ["LintErrors"] = 3 });
        await DeliverFixAsync(host);
        await DeliverCiAsync(host, id, ciIndex: 1, headSha: BaseSha, extra: new() { ["LintErrors"] = 0 });
        var output = await OutputAsync(host, id);

        output["passed"].Should().Be(false, "a pass on some other commit verifies nothing");
        output["escalated"].Should().Be(true);
        output["escalationReason"].Should().Be("ci-sha-mismatch");
    }

    [Test]
    public async Task No_branch_means_no_fix_run_and_an_escalation()
    {
        await using var host = await HostAsync();
        var id = await StartAsync(host, branch: "");
        await DeliverCiAsync(host, id, ciIndex: 0, headSha: BaseSha, extra: new() { ["LintErrors"] = 3 });
        var output = await OutputAsync(host, id);

        output["passed"].Should().Be(false);
        output["escalationReason"].Should().Be("no-branch");
        _world.Fixes.Should().BeEmpty();
    }

    [Test]
    public async Task Two_fixes_that_leave_major_issues_end_at_the_escalation_terminal_with_retry_exhausted()
    {
        _world.FixCommits.Enqueue(FixSha);
        _world.FixCommits.Enqueue(FixSha2);
        await using var host = await HostAsync();
        var id = await StartAsync(host);
        await DeliverCiAsync(host, id, ciIndex: 0, headSha: BaseSha, extra: new() { ["LintErrors"] = 3 });
        await DeliverFixAsync(host, fixIndex: 0);
        await DeliverCiAsync(host, id, ciIndex: 1, headSha: FixSha, extra: new() { ["LintErrors"] = 2 });
        await DeliverFixAsync(host, fixIndex: 1);
        await DeliverCiAsync(host, id, ciIndex: 2, headSha: FixSha2, extra: new() { ["LintErrors"] = 1 });
        var output = await OutputAsync(host, id);

        output["passed"].Should().Be(false);
        output["escalated"].Should().Be(true, "the escalation terminal runs after the loop, behind its first-branch join");
        output["escalationReason"].Should().Be(TestingEvents.ReasonRetryExhausted);
        _world.Fixes.Should().HaveCount(2);
        _world.EventTypes().Should().Contain(TestingEvents.GateEscalated);
    }

    [Test]
    public async Task A_fix_run_that_reports_the_pre_fix_head_pushed_nothing_and_escalates()
    {
        _world.FixCommits.Enqueue(BaseSha); // e.g. it only dirtied a submodule, so the runner made no commit
        await using var host = await HostAsync();
        var id = await StartAsync(host);
        await DeliverCiAsync(host, id, ciIndex: 0, headSha: BaseSha, extra: new() { ["LintErrors"] = 3 });
        await DeliverFixAsync(host);
        var output = await OutputAsync(host, id);

        output["passed"].Should().Be(false);
        output["escalationReason"].Should().Be("fix-no-commit");
        _world.Triggers.Should().Be(1);
    }

    [Test]
    public async Task No_tenant_means_no_fix_run_and_an_escalation()
    {
        await using var host = await HostAsync();
        var id = await StartAsync(host, tenant: "");
        await DeliverCiAsync(host, id, ciIndex: 0, headSha: BaseSha, extra: new() { ["LintErrors"] = 3 });
        var output = await OutputAsync(host, id);

        output["passed"].Should().Be(false);
        output["escalationReason"].Should().Be(TestingEvents.ReasonNoTenant);
        _world.Fixes.Should().BeEmpty();
    }

    [Test]
    public async Task A_repository_url_is_dispatched_as_owner_and_repo()
    {
        await using var host = await HostAsync();
        var id = await StartAsync(host, repository: "https://github.com/acme/widgets.git");
        await DeliverCiAsync(host, id, ciIndex: 0, headSha: BaseSha, extra: new() { ["LintErrors"] = 3 });
        await DeliverFixAsync(host);
        await DeliverCiAsync(host, id, ciIndex: 1, headSha: FixSha, extra: new() { ["LintErrors"] = 0 });
        var output = await OutputAsync(host, id);

        _world.Fixes.Single().Repository.Should().Be(Repo);
        output["passed"].Should().Be(true);
    }

    // ── CI_TRIGGERED.SUCCESS only after the trigger succeeded ─────────────────

    [Test]
    public async Task A_failed_trigger_never_records_CI_triggered_success()
    {
        _world.TriggerFails = true;
        await using var host = await HostAsync();
        var id = await StartAsync(host);
        var output = await OutputAsync(host, id);

        output["passed"].Should().Be(false);
        output["escalationReason"].Should().Be(TestingEvents.ReasonCiTriggerFailed);
        _world.EventTypes().Should().Contain(TestingEvents.CiTriggeredFailed).And.NotContain(TestingEvents.CiTriggeredSuccess);
    }

    // ══ Harness ═══════════════════════════════════════════════════════════

    private sealed class World
    {
        public ConcurrentQueue<AgentExecutionRequest> Fixes { get; } = new();
        public ConcurrentQueue<string> Events { get; } = new();
        private int _triggers;
        public int Triggers => _triggers;
        public int NextTrigger() => Interlocked.Increment(ref _triggers);
        public bool TriggerFails { get; set; }
        public bool FixRunOk { get; set; } = true;
        public string FixCommit { get; set; } = FixSha;
        /// <summary>Per-attempt commits; when empty every attempt reports <see cref="FixCommit"/>.</summary>
        public ConcurrentQueue<string> FixCommits { get; } = new();
        public string FixReceipt { get; set; } = GoodReceipt;
        public string EventBodies() => string.Join("\n", Events);
        public List<string?> EventTypes() => ElsaRuntimeHarness.EventsIn(Events)
            .Select(e => e.GetProperty("eventType").GetString()).ToList();
    }

    private async Task<ServiceProvider> HostAsync()
    {
        var world = _world;
        var services = new ServiceCollection();
        services.AddLogging();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tamma:ApiUrl"] = "http://tamma.test",
            ["Engine:CallbackUrl"] = "http://engine.test",
            ["Tamma:KbApiUrl"] = "http://tamma.test",
        }).Build();
        services.AddSingleton<IConfiguration>(config);

        var api = new ScriptedApi(world);
        services.AddSingleton<IHttpClientFactory>(new SingleClientFactory(api));
        services.AddSingleton(_ => new Tamma.Activities.LlmCall.TammaApiClient(
            new HttpClient(api), NullLogger<Tamma.Activities.LlmCall.TammaApiClient>.Instance, config));
        services.AddSingleton<IAgentDispatchService>(new FakeDispatch(world));
        services.AddSingleton<IAgentResultCollectorService>(new FakeCollector(world));
        services.AddSingleton<PendingAgentRunCompletionBuffer>();

        services.AddElsa(elsa =>
        {
            elsa.AddActivitiesFrom<WaitForAgentRunActivity>();
            elsa.AddWorkflow<TestingWorkflow>();
            elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });

        var provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(provider);
        return provider;
    }

    private static async Task<string> StartAsync(IServiceProvider provider, string branch = Branch,
        string? tenant = null, string repository = Repo)
    {
        var client = await provider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync();
        var response = await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = Elsa.Workflows.Models.WorkflowDefinitionHandle.ByDefinitionId("testing-pipeline"),
            Input = new Dictionary<string, object>
            {
                ["SessionId"] = Guid.NewGuid(),
                ["Repository"] = repository,
                ["Branch"] = branch,
                ["SkillLevel"] = 3,
                ["tenantId"] = tenant ?? Tenant.ToString(),
                ["issueNumber"] = Issue,
            },
        });
        return response.WorkflowInstanceId;
    }

    private static async Task<IDictionary<string, object>> OutputAsync(IServiceProvider provider, string instanceId)
    {
        WorkflowState state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, instanceId, TimeSpan.FromSeconds(60));
        return state.Output;
    }

    /// <summary>
    /// Resume the instance's <paramref name="ciIndex"/>-th CI wait with what the API's poller
    /// sends (status, buildPassed, headSha) plus any <paramref name="extra"/> numbers.
    /// </summary>
    private async Task DeliverCiAsync(IServiceProvider provider, string instanceId, int ciIndex, string headSha,
        string conclusion = "success", Dictionary<string, object>? extra = null)
    {
        await ElsaRuntimeHarness.UntilAsync(() => _world.Triggers > ciIndex, $"CI trigger #{ciIndex + 1}");
        var store = provider.GetRequiredService<IBookmarkStore>();
        Elsa.Workflows.Runtime.Entities.StoredBookmark? bookmark = null;
        await ElsaRuntimeHarness.UntilAsync(async () =>
        {
            bookmark = (await store.FindManyAsync(new BookmarkFilter
                {
                    WorkflowInstanceId = instanceId,
                    Name = WaitForCIResultsActivity.CiWaitStimulusName,
                }, CancellationToken.None))
                .FirstOrDefault(b => JsonSerializer.Serialize(b.Payload).Contains($"run-{ciIndex + 1}\"", StringComparison.Ordinal));
            return bookmark is not null;
        }, $"CI wait #{ciIndex + 1}");

        var input = new Dictionary<string, object>
        {
            ["Status"] = conclusion,
            ["BuildPassed"] = conclusion == "success",
            ["HeadSha"] = headSha,
        };
        foreach (var (k, v) in extra ?? new()) input[k] = v;

        var client = await provider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
        await client.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = bookmark!.Id, Input = input });
    }

    private async Task DeliverFixAsync(IServiceProvider provider, int fixIndex = 0)
    {
        AgentExecutionRequest? run = null;
        await ElsaRuntimeHarness.UntilAsync(() =>
        {
            run = _world.Fixes.Skip(fixIndex).FirstOrDefault();
            return run is not null;
        }, $"auto-fix run #{fixIndex + 1}");
        var store = provider.GetRequiredService<IBookmarkStore>();
        var name = LifecycleBookmarks.ForAgentRun(Tenant.ToString(), Repo, run!.RunRef, run.SessionId);
        await ElsaRuntimeHarness.UntilAsync(async () =>
            (await store.FindManyAsync(new BookmarkFilter { Name = name }, CancellationToken.None)).Any(), "the auto-fix wait");

        var result = await AgentRunResumeEndpoint.Resume(
            new AgentRunResumeEndpoint.ResumeRequest(Tenant.ToString(), Repo, run.RunRef, run.SessionId, name, null,
                WorkflowRunId: 4000, Status: "completed", Conclusion: _world.FixRunOk ? "success" : "failure",
                WorkflowRunUrl: "u", ArtifactsUrl: "a", DurationSeconds: 60),
            store, provider.GetRequiredService<IWorkflowRuntime>(),
            provider.GetRequiredService<PendingAgentRunCompletionBuffer>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>(), CancellationToken.None);
        result.GetType().Name.Should().StartWith("Ok", "the auto-fix wait must be resumed");
    }

    private sealed class FakeDispatch(World world) : IAgentDispatchService
    {
        public Task<AgentDispatchResult> DispatchAsync(AgentExecutionRequest request, CancellationToken cancellationToken = default)
        {
            world.Fixes.Enqueue(request);
            return Task.FromResult(new AgentDispatchResult(true, "https://gh.test/run", null, DateTime.UtcNow));
        }
    }

    private sealed class FakeCollector(World world) : IAgentResultCollectorService
    {
        public Task<AgentExecutionResult> CollectAsync(AgentExecutionRequest request, AgentMonitorResult monitor, CancellationToken cancellationToken = default)
        {
            if (!world.FixRunOk)
                return Task.FromResult(new AgentExecutionResult(false, null, null, "", Array.Empty<string>(), 0, null, 0, 60,
                    "the agent step failed", null, request.AgentProvider, "1.0", ExecutionModeNames.GitHubActions));
            var commit = world.FixCommits.TryDequeue(out var next) ? next : world.FixCommit;
            var files = string.IsNullOrEmpty(commit) ? Array.Empty<string>() : new[] { "src/a.js" };
            return Task.FromResult(new AgentExecutionResult(true, 7, null, commit, files, files.Length, null, 10, 60,
                null, "fix", request.AgentProvider, "1.0", ExecutionModeNames.GitHubActions, ReportJson: world.FixReceipt));
        }
    }

    private sealed class ScriptedApi(World world) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            if (path.EndsWith("/api/engine/events", StringComparison.Ordinal))
            {
                world.Events.Enqueue(body);
                return Json(HttpStatusCode.Created, new { ok = true });
            }
            if (path.EndsWith("/test-runs", StringComparison.Ordinal))
            {
                if (world.TriggerFails)
                    return Json(HttpStatusCode.OK, new { success = false, failureCode = "platform_error", failureReason = "the platform refused the dispatch" });
                var n = world.NextTrigger();
                return Json(HttpStatusCode.OK, new { success = true, testRun = new { runId = $"run-{n}", status = "queued" } });
            }
            return Json(HttpStatusCode.OK, new { ok = true, success = true });
        }

        private static HttpResponseMessage Json(HttpStatusCode status, object body)
            => new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
