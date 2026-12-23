using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.State;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.AgentDispatch.Models;
using Tamma.Activities.Core;
using Tamma.Activities.Documents;
using Tamma.Core.CodeReview;
using Tamma.Core.Documents.Policy;
using Tamma.Core.Security;
using Tamma.ElsaServer.Endpoints;
using Tamma.ElsaServer.Workflows;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// The code review panel and the security scan, run on Elsa's runtime: the REAL workflows,
/// the REAL <see cref="WaitForAgentRunActivity"/> suspending on its bookmark, completions
/// delivered through the REAL <see cref="AgentRunResumeEndpoint"/>, and Tamma.Api played by
/// a scripted handler. The full cycle around them is in
/// <see cref="SingleIssueCycleCrashReEntryTests"/>.
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(ElsaRuntimeHarness.Category)]
public class ReviewGateExecutionTests
{
    private static readonly Guid Tenant = Guid.Parse("58905890-5890-5890-5890-589058905890");
    private const string Repo = "acme/widgets";
    private const string Branch = "tamma/issue-42";
    private const string BaseBranch = "develop";
    private const int Issue = 42;

    private World _world = null!;

    [SetUp]
    public void SetUp() => _world = new World();

    // ── The roster comes from the panel rules ────────────────────────────

    private static string Rules(params string[] roles) => AcceptanceRulesJson.Serialize((AcceptanceDefaults.Rules with
    {
        ReviewerSelection = new ReviewerSelection(ReviewerMode.Panel, null, roles, null, ReviewDecisionRule.Unanimous),
    }).Validate());

    [Test]
    public async Task The_panel_runs_exactly_the_roles_its_rules_name_each_with_its_own_review_action()
    {
        await using var host = await HostAsync();
        var id = await StartAsync(host, CodeReviewPanelWorkflow.DefinitionId, PanelInput(Rules("security", "architect")));
        await DeliverAsync(host, CodeReviewPanel.SessionId(Issue, "security"));
        await DeliverAsync(host, CodeReviewPanel.SessionId(Issue, "architect"));
        var output = await OutputAsync(host, id);

        output["decision"].Should().Be("approve");
        output["findingsPosted"].Should().Be(true);
        _world.RenderedPrompts.Should().Equal("security/code-review-security", "architect/code-review-architecture");
        _world.Reviews.Should().HaveCount(2);
        _world.Reviews.Should().OnlyContain(r => r.Task == "review", "every member is a read-only review run");
        _world.Reviews.Should().OnlyContain(r => r.RunRef == BaseBranch && r.BranchName == Branch,
            "the base branch's runner reviews the PR branch; the PR branch is only data");
    }

    [Test]
    public async Task A_single_reviewer_rule_is_a_panel_of_one()
    {
        await using var host = await HostAsync();
        var id = await StartAsync(host, CodeReviewPanelWorkflow.DefinitionId,
            PanelInput(AcceptanceRulesJson.Serialize(AcceptanceDefaults.Rules)));
        await DeliverAsync(host, CodeReviewPanel.SessionId(Issue, "architect"));
        var output = await OutputAsync(host, id);

        output["decision"].Should().Be("approve");
        _world.RenderedPrompts.Should().Equal("architect/code-review-architecture");
    }

    [Test]
    public async Task Rules_naming_a_role_with_no_diff_review_seat_fail_closed_and_run_nothing()
    {
        await using var host = await HostAsync();
        var id = await StartAsync(host, CodeReviewPanelWorkflow.DefinitionId, PanelInput(Rules("security", "devops")));
        var output = await OutputAsync(host, id);

        output["decision"].Should().Be("unreadable");
        output["detail"].ToString().Should().Contain("devops");
        _world.Reviews.Should().BeEmpty();
        _world.PrComments.Should().ContainSingle().Which.Should().Contain("no usable result").And.Contain("not an approval");
    }

    // ── Desktop #503: each reviewer runs on a different model than the author ──

    [Test]
    public async Task EachReviewer_IsAskedForAModelOtherThanTheAuthors_AndTheEventSaysWhichRan()
    {
        var input = PanelInput(Rules("security"));
        input["authorModel"] = "claude-opus-5-5";
        await using var host = await HostAsync();
        var id = await StartAsync(host, CodeReviewPanelWorkflow.DefinitionId, input);
        await DeliverAsync(host, CodeReviewPanel.SessionId(Issue, "security"));
        (await OutputAsync(host, id))["decision"].Should().Be("approve");

        _world.Reviews.Single().PlanJson.Should().Contain("\"model\":\"claude-sonnet-5-5\"");
        var member = _world.EventBodies().Split('\n')
            .SelectMany(b => System.Text.Json.JsonDocument.Parse(b).RootElement.GetProperty("events").EnumerateArray())
            .Single(e => e.GetProperty("eventType").GetString() == ReviewGateEvents.MemberReviewed)
            .GetProperty("data");
        member.GetProperty("authorModel").GetString().Should().Be("claude-opus-5-5");
        member.GetProperty("reviewerModel").GetString().Should().Be("claude-sonnet-5-5");
        member.GetProperty("reviewerModelUsed").GetString().Should().Be("claude-sonnet-5-5");
        member.GetProperty("reviewerIndependent").GetBoolean().Should().BeTrue();
    }

    [Test]
    public async Task ARunnerThatIgnoresTheModel_IsRecordedAsNotIndependent()
    {
        _world.RunnerModel = "claude-opus-5-5"; // e.g. an older runner: the review ran on the author's model
        var input = PanelInput(Rules("security"));
        input["authorModel"] = "claude-opus-5-5";
        await using var host = await HostAsync();
        var id = await StartAsync(host, CodeReviewPanelWorkflow.DefinitionId, input);
        await DeliverAsync(host, CodeReviewPanel.SessionId(Issue, "security"));
        await OutputAsync(host, id);

        var member = _world.EventBodies().Split('\n')
            .SelectMany(b => System.Text.Json.JsonDocument.Parse(b).RootElement.GetProperty("events").EnumerateArray())
            .Single(e => e.GetProperty("eventType").GetString() == ReviewGateEvents.MemberReviewed)
            .GetProperty("data");
        member.GetProperty("reviewerModel").GetString().Should().Be("claude-sonnet-5-5", "the choice was a different model");
        member.GetProperty("reviewerModelUsed").GetString().Should().Be("claude-opus-5-5");
        member.GetProperty("reviewerIndependent").GetBoolean().Should().BeFalse("what actually ran decides");
        member.GetProperty("sameProviderFallback").GetBoolean().Should().BeTrue("a runner review can only run on claude-code");
    }

    [Test]
    public async Task APanelRerunForTheSameIssueAndRoundUsesAFreshRunnerSession()
    {
        await using var host = await HostAsync();
        for (var i = 0; i < 2; i++)
        {
            var id = await StartAsync(host, CodeReviewPanelWorkflow.DefinitionId, PanelInput(Rules("security")));
            await DeliverAsync(host, CodeReviewPanel.SessionId(Issue, "security"));
            (await OutputAsync(host, id))["decision"].Should().Be("approve");
        }

        _world.Reviews.Select(r => r.SessionId).Should().HaveCount(2).And.OnlyHaveUniqueItems();
    }

    // ── Fail closed ──────────────────────────────────────────────────────

    [Test]
    public async Task A_review_that_cannot_be_dispatched_stops_the_panel_and_the_result_is_unreadable()
    {
        _world.RefuseDispatchFor = "security"; // e.g. the runner is too old for a review
        await using var host = await HostAsync();
        var id = await StartAsync(host, CodeReviewPanelWorkflow.DefinitionId, PanelInput());
        await DeliverAsync(host, CodeReviewPanel.SessionId(Issue, "senior_developer"));
        var output = await OutputAsync(host, id);

        output["decision"].Should().Be("unreadable");
        output["detail"].ToString().Should().Contain("security").And.Contain("could not be dispatched");
        _world.Reviews.Select(r => RoleOf(r.SessionId)).Should().Equal(
            new[] { "senior_developer" },
            "the next runs would be refused too, so the panel stops");
        _world.EventBodies().Should().Contain(ReviewGateEvents.PanelCompleted).And.Contain(ReviewGateEvents.MemberReviewed);
    }

    [Test]
    public async Task A_member_whose_prompt_cannot_be_resolved_is_recorded_and_the_others_still_review()
    {
        _world.FailPromptFor = "security";
        await using var host = await HostAsync();
        var id = await StartAsync(host, CodeReviewPanelWorkflow.DefinitionId, PanelInput());
        foreach (var role in new[] { "senior_developer", "tester", "architect" })
            await DeliverAsync(host, CodeReviewPanel.SessionId(Issue, role));
        var output = await OutputAsync(host, id);

        output["decision"].Should().Be("unreadable", "three approvals and a missing review are not an approval");
        _world.Reviews.Should().HaveCount(3);
        var members = CodeReviewPanel.ParseMembers(output["membersJson"].ToString());
        members.Should().HaveCount(4);
        members.Single(m => m.Role == "security").Error.Should().Contain("prompt unavailable");
        _world.PrComments.Single().Should().Contain("security").And.Contain("no verdict");
    }

    [Test]
    public async Task Findings_from_several_members_are_all_posted_and_request_changes_wins()
    {
        _world.Verdicts["security"] = ("request_changes", "[{\"File\":\"src/a.cs\",\"Line\":3,\"Comment\":\"injection\",\"Severity\":\"critical\"}]");
        _world.Verdicts["tester"] = ("request_changes", "[{\"File\":\"src/b.cs\",\"Line\":null,\"Comment\":\"no test for the new branch\",\"Severity\":\"major\"}]");
        await using var host = await HostAsync();
        var id = await StartAsync(host, CodeReviewPanelWorkflow.DefinitionId, PanelInput());
        foreach (var role in CodeReviewPanelHelper.DefaultRoster.Select(r => Tamma.Api.Services.Agents.AgentRoleExtensions.ToWire(r)))
            await DeliverAsync(host, CodeReviewPanel.SessionId(Issue, role));
        var output = await OutputAsync(host, id);

        output["decision"].Should().Be("request_changes");
        Convert.ToInt32(output["findingsCount"]).Should().Be(2);
        var summary = _world.PrComments.Single();
        summary.Should().Contain("src/a.cs:3").And.Contain("injection").And.Contain("no test for the new branch");
        _world.PrLineComments.Should().ContainSingle("only the finding with a line is anchored; the summary lists both")
            .Which.Should().StartWith("src/a.cs:3 ");
    }

    [Test]
    public async Task A_refused_line_comment_does_not_lose_the_finding_or_fail_the_post()
    {
        _world.Verdicts["security"] = ("request_changes", "[{\"File\":\"src/a.cs\",\"Line\":3,\"Comment\":\"injection\",\"Severity\":\"critical\"}]");
        _world.RefuseLineComments = true; // e.g. the line is not in the diff
        await using var host = await HostAsync();
        var id = await StartAsync(host, CodeReviewPanelWorkflow.DefinitionId, PanelInput(Rules("security")));
        await DeliverAsync(host, CodeReviewPanel.SessionId(Issue, "security"));
        var output = await OutputAsync(host, id);

        output["decision"].Should().Be("request_changes");
        output["findingsPosted"].Should().Be(true);
        _world.PrComments.Single().Should().Contain("src/a.cs:3").And.Contain("injection");
    }

    // ── A platform with no read-only review mode ─────────────────────────

    [Test]
    public async Task On_gitlab_the_panel_is_skipped_with_an_audit_event_and_says_so_on_the_pull_request()
    {
        _world.PlatformKind = "gitlab";
        await using var host = await HostAsync();
        var id = await StartAsync(host, CodeReviewPanelWorkflow.DefinitionId, PanelInput());
        var output = await OutputAsync(host, id);

        output["decision"].Should().Be("skipped");
        output["findingsPosted"].Should().Be(true);
        _world.Reviews.Should().BeEmpty();
        _world.RenderedPrompts.Should().BeEmpty();
        _world.EventBodies().Should().Contain(ReviewGateEvents.PanelSkipped).And.NotContain(ReviewGateEvents.PanelCompleted);
        _world.PrComments.Single().Should().Contain("did not run").And.Contain("not an approval");
    }

    [Test]
    public async Task An_unreachable_capability_probe_does_not_skip_the_panel()
    {
        _world.ProbeFails = true;
        await using var host = await HostAsync();
        var id = await StartAsync(host, CodeReviewPanelWorkflow.DefinitionId, PanelInput(Rules("security")));
        await DeliverAsync(host, CodeReviewPanel.SessionId(Issue, "security"));
        (await OutputAsync(host, id))["decision"].Should().Be("approve");
    }

    // ── The security scan ────────────────────────────────────────────────

    [Test]
    public async Task A_clean_scan_passes_and_names_the_scanner_that_did_not_run()
    {
        await using var host = await HostAsync();
        var id = await StartAsync(host, SecurityScanWorkflow.DefinitionId, ScanInput());
        await DeliverAsync(host, SecurityScanGate.SessionId(Issue));
        var output = await OutputAsync(host, id);

        output["status"].Should().Be("passed");
        output["reported"].Should().Be(true);
        _world.Scans.Should().ContainSingle().Which.Task.Should().Be("security-scan");
        _world.Scans.Single().RunRef.Should().Be(BaseBranch, "the base branch's runner scans the PR branch");
        _world.Scans.Single().BranchName.Should().Be(Branch);
        _world.Scans.Single().PlanJson.Should().Contain("\"baseBranch\":\"develop\"");
        _world.PrComments.Single().Should().Contain("security scan: passed").And.Contain("semgrep");
        _world.EventBodies().Should().Contain(ReviewGateEvents.ScanPassed);
    }

    [Test]
    public async Task A_scan_whose_report_claims_passed_but_lists_a_critical_finding_is_blocked()
    {
        _world.ScanReportJson = _world.ScanReportJson!.Replace("\"findings\":[]",
            "\"findings\":[{\"scanner\":\"npm-audit\",\"kind\":\"dependencies\",\"severity\":\"critical\",\"title\":\"Prototype pollution\",\"package\":\"lodash\",\"version\":\"4.17.0\"}]");
        await using var host = await HostAsync();
        var id = await StartAsync(host, SecurityScanWorkflow.DefinitionId, ScanInput());
        await DeliverAsync(host, SecurityScanGate.SessionId(Issue));
        var output = await OutputAsync(host, id);

        output["status"].Should().Be("blocked", "Tamma decides from the findings, not from the runner's status");
        _world.PrComments.Single().Should().Contain("blocked").And.Contain("lodash@4.17.0").And.Contain("Prototype pollution");
        _world.EventBodies().Should().Contain(ReviewGateEvents.ScanBlocked);
    }

    [Test]
    public async Task A_scan_that_cannot_be_dispatched_is_unavailable_never_passed()
    {
        _world.RefuseDispatchFor = "scan";
        await using var host = await HostAsync();
        var id = await StartAsync(host, SecurityScanWorkflow.DefinitionId, ScanInput());
        var output = await OutputAsync(host, id);

        output["status"].Should().Be("unavailable");
        output["detail"].ToString().Should().Contain("could not be dispatched");
        output["reported"].Should().Be(true);
        _world.PrComments.Single().Should().Contain("could not run").And.Contain("not passed");
        _world.EventBodies().Should().Contain(ReviewGateEvents.ScanUnavailable).And.NotContain(ReviewGateEvents.ScanPassed);
    }

    [Test]
    public async Task A_scan_missing_its_secrets_scanner_is_unavailable()
    {
        _world.ScanReportJson = "{\"status\":\"passed\",\"scanners\":[{\"name\":\"gitleaks\",\"kind\":\"secrets\",\"status\":\"unavailable\",\"reason\":\"the gitleaks 8.30.1 download failed its checksum\"},{\"name\":\"npm-audit\",\"kind\":\"dependencies\",\"status\":\"ran\"}],\"findings\":[]}";
        await using var host = await HostAsync();
        var id = await StartAsync(host, SecurityScanWorkflow.DefinitionId, ScanInput());
        await DeliverAsync(host, SecurityScanGate.SessionId(Issue));
        var output = await OutputAsync(host, id);

        output["status"].Should().Be("unavailable");
        output["detail"].ToString().Should().Contain("gitleaks").And.Contain("checksum");
    }

    [Test]
    public async Task A_scan_result_the_platform_refuses_is_not_reported()
    {
        _world.PrCommentsAccepted = false;
        await using var host = await HostAsync();
        var id = await StartAsync(host, SecurityScanWorkflow.DefinitionId, ScanInput());
        await DeliverAsync(host, SecurityScanGate.SessionId(Issue));
        var output = await OutputAsync(host, id);

        output["status"].Should().Be("passed");
        output["reported"].Should().Be(false, "the caller must not treat an unposted result as recorded");
        output["error"].ToString().Should().Contain("did not accept");
    }

    // ══ Harness ═══════════════════════════════════════════════════════════

    private static Dictionary<string, object> PanelInput(string? rulesJson = null)
    {
        var input = new Dictionary<string, object>
        {
            ["repository"] = Repo, ["branchName"] = Branch, ["baseBranch"] = "develop", ["issueNumber"] = Issue,
            ["prNumber"] = 7, ["prUrl"] = "https://gh.test/pr/7", ["workItemJson"] = "{\"title\":\"widgets\"}",
            ["conventions"] = "", ["tenantId"] = Tenant.ToString(),
        };
        if (rulesJson is not null) input["panelRulesJson"] = rulesJson;
        return input;
    }

    private static Dictionary<string, object> ScanInput() => new()
    {
        ["repository"] = Repo, ["branchName"] = Branch, ["baseBranch"] = "develop", ["issueNumber"] = Issue,
        ["prNumber"] = 7, ["tenantId"] = Tenant.ToString(),
    };

    private sealed class World
    {
        public ConcurrentQueue<AgentExecutionRequest> Reviews { get; } = new();
        public ConcurrentQueue<AgentExecutionRequest> Scans { get; } = new();
        /// <summary>The model the fake runner reports; null = the plan's model.</summary>
        public string? RunnerModel { get; set; }
        public ConcurrentQueue<string> RenderedPrompts { get; } = new();
        public ConcurrentQueue<string> PrComments { get; } = new();
        public ConcurrentQueue<string> PrLineComments { get; } = new();
        public ConcurrentQueue<string> Events { get; } = new();
        /// <summary>Per-role verdict and comments; a role not listed approves with no comments.</summary>
        public ConcurrentDictionary<string, (string Decision, string CommentsJson)> Verdicts { get; } = new();
        /// <summary>A role (or "scan") whose dispatch the platform refuses.</summary>
        public string? RefuseDispatchFor { get; set; }
        public string? FailPromptFor { get; set; }
        public string PlatformKind { get; set; } = "github";
        public bool ProbeFails { get; set; }
        public bool PrCommentsAccepted { get; set; } = true;
        public bool RefuseLineComments { get; set; }
        public string? ScanReportJson { get; set; } =
            "{\"status\":\"passed\",\"scanners\":[{\"name\":\"gitleaks\",\"kind\":\"secrets\",\"status\":\"ran\"}," +
            "{\"name\":\"npm-audit\",\"kind\":\"dependencies\",\"status\":\"ran\"}," +
            "{\"name\":\"semgrep\",\"kind\":\"sast\",\"status\":\"unavailable\",\"reason\":\"semgrep is not installed on this runner\"}],\"findings\":[]}";

        public string EventBodies() => string.Join("\n", Events);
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
            elsa.AddWorkflow<CodeReviewPanelWorkflow>();
            elsa.AddWorkflow<SecurityScanWorkflow>();
            elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });

        var provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(provider);
        return provider;
    }

    private static async Task<string> StartAsync(IServiceProvider provider, string definitionId, IDictionary<string, object> input)
    {
        var client = await provider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync();
        var response = await client.CreateAndRunInstanceAsync(new Elsa.Workflows.Runtime.Messages.CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = Elsa.Workflows.Models.WorkflowDefinitionHandle.ByDefinitionId(definitionId),
            Input = input,
        });
        return response.WorkflowInstanceId;
    }

    private static async Task<IDictionary<string, object>> OutputAsync(IServiceProvider provider, string instanceId)
    {
        WorkflowState state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, instanceId, TimeSpan.FromSeconds(60));
        return state.Output;
    }

    private async Task DeliverAsync(IServiceProvider provider, string sessionPrefix)
    {
        var store = provider.GetRequiredService<IBookmarkStore>();
        var until = DateTime.UtcNow.AddSeconds(30);
        string? session = null;
        string? name = null;
        while (name is null)
        {
            foreach (var run in _world.Scans.Concat(_world.Reviews).Reverse())
            {
                if (!run.SessionId.StartsWith(sessionPrefix + "-", StringComparison.Ordinal)) continue;
                var bookmark = LifecycleBookmarks.ForAgentRun(Tenant.ToString(), Repo, BaseBranch, run.SessionId);
                if (!(await store.FindManyAsync(new BookmarkFilter { Name = bookmark }, CancellationToken.None)).Any()) continue;
                session = run.SessionId;
                name = bookmark;
                break;
            }
            if (name is not null) break;
            if (DateTime.UtcNow > until) Assert.Fail($"the wait for {sessionPrefix} never appeared");
            await Task.Delay(50);
        }

        var result = await AgentRunResumeEndpoint.Resume(
            new AgentRunResumeEndpoint.ResumeRequest(Tenant.ToString(), Repo, BaseBranch, session!, name, null,
                WorkflowRunId: 3000, Status: "completed", Conclusion: "success",
                WorkflowRunUrl: "u", ArtifactsUrl: "a", DurationSeconds: 60),
            store, provider.GetRequiredService<IWorkflowRuntime>(),
            provider.GetRequiredService<PendingAgentRunCompletionBuffer>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>(), CancellationToken.None);
        result.GetType().Name.Should().StartWith("Ok", $"the wait for {session} must be resumed");
    }

    private static string RoleOf(string sessionId)
    {
        // adl-{issue}-review-{role}-{round}-{runKey}
        var parts = sessionId.Split('-');
        return string.Join('-', parts[3..^2]);
    }

    private sealed class FakeDispatch(World world) : IAgentDispatchService
    {
        public Task<AgentDispatchResult> DispatchAsync(AgentExecutionRequest request, CancellationToken cancellationToken = default)
        {
            var who = request.Task == "security-scan" ? "scan" : RoleOf(request.SessionId);
            if (world.RefuseDispatchFor == who)
                return Task.FromResult(new AgentDispatchResult(false, null,
                    "The Tamma runner is too old, so the run was not dispatched.", DateTime.UtcNow));
            if (request.Task == "security-scan") world.Scans.Enqueue(request);
            else world.Reviews.Enqueue(request);
            return Task.FromResult(new AgentDispatchResult(true, "https://gh.test/run", null, DateTime.UtcNow));
        }
    }

    private sealed class FakeCollector(World world) : IAgentResultCollectorService
    {
        public Task<AgentExecutionResult> CollectAsync(AgentExecutionRequest request, AgentMonitorResult monitor, CancellationToken cancellationToken = default)
        {
            if (request.Task == "security-scan")
                return Task.FromResult(new AgentExecutionResult(world.ScanReportJson is not null, 7, null, "sha", Array.Empty<string>(), 0, null, 0, 30,
                    world.ScanReportJson is null ? "no report" : null, "scan", request.AgentProvider, "1.2.0",
                    ExecutionModeNames.GitHubActions, SecurityScanJson: world.ScanReportJson));

            var (decision, comments) = world.Verdicts.TryGetValue(RoleOf(request.SessionId), out var v) ? v : ("approve", "[]");
            return Task.FromResult(new AgentExecutionResult(true, 7, null, "sha", Array.Empty<string>(), 0, true, 10, 60, null, "review",
                request.AgentProvider, "1.0", ExecutionModeNames.GitHubActions,
                ReviewDecision: decision, ReviewSummary: "looked at the diff", ReviewCommentsJson: comments,
                AgentModel: world.RunnerModel ?? ModelInPlan(request.PlanJson))); // a 1.12.0 runner runs the plan's model
        }

        private static string? ModelInPlan(string? planJson)
        {
            if (string.IsNullOrWhiteSpace(planJson)) return null;
            using var doc = System.Text.Json.JsonDocument.Parse(planJson);
            return doc.RootElement.TryGetProperty("model", out var m) ? m.GetString() : null;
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
            if (path.Contains("/api/prompts/", StringComparison.Ordinal) && path.EndsWith("/render", StringComparison.Ordinal))
            {
                var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (world.FailPromptFor == parts[^3]) return Json(HttpStatusCode.InternalServerError, new { error = "no persona for this role" });
                world.RenderedPrompts.Enqueue($"{parts[^3]}/{parts[^2]}");
                return Json(HttpStatusCode.OK, new { renderedTemplate = "Review this pull request.", renderedSystemPrompt = "" });
            }
            if (path.EndsWith("/capabilities", StringComparison.Ordinal))
                return world.ProbeFails
                    ? Json(HttpStatusCode.InternalServerError, new { error = "probe down" })
                    : Json(HttpStatusCode.OK, new { success = true, platformKind = world.PlatformKind, capabilities = Array.Empty<string>() });
            if (path.EndsWith("/review-comments", StringComparison.Ordinal))
            {
                if (world.RefuseLineComments || !world.PrCommentsAccepted) return Json(HttpStatusCode.OK, new { success = false, outcome = "validation_failed" });
                using var doc = JsonDocument.Parse(body);
                world.PrLineComments.Enqueue($"{doc.RootElement.GetProperty("path").GetString()}:{doc.RootElement.GetProperty("line").GetInt32()} {doc.RootElement.GetProperty("body").GetString()}");
                return Json(HttpStatusCode.OK, new { success = true });
            }
            if (path.EndsWith("/comments", StringComparison.Ordinal))
            {
                if (!world.PrCommentsAccepted) return Json(HttpStatusCode.OK, new { success = false, outcome = "platform_error" });
                using var doc = JsonDocument.Parse(body);
                world.PrComments.Enqueue(doc.RootElement.GetProperty("body").GetString() ?? "");
                return Json(HttpStatusCode.OK, new { success = true });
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
