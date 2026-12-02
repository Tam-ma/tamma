using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Core;
using Tamma.Activities.Documents;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Resume;
using Tamma.Core.Requirements;
using Tamma.ElsaServer.Endpoints;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Ask for requirements before planning, end to end on Elsa's runtime. The REAL
/// <see cref="SingleIssueCycleWorkflow"/> and the REAL <see cref="ClarifyingQuestionsWorkflow"/>
/// run with its REAL <see cref="WaitForDocumentInputActivity"/>; answers arrive through the REAL
/// <see cref="IssueReplyResumeEndpoint"/> (what the issue-comment webhook calls), and the timeout
/// fires the wait's REAL durable timer. Leaf children (ambiguity scoring, the document lifecycle,
/// context gathering, planning, issue updates) are stubs; Tamma.Api is a scripted HTTP fake.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
[NonParallelizable]
public class SingleIssueCycleClarificationRuntimeTests
{
    private static readonly Guid Tenant = Guid.Parse("51515151-6262-7373-8484-959595959595");
    private const string Repo = "acme/widgets";
    private const int Issue = 42;

    private Api _api = null!;
    private ReEntry _reEntry = null!;

    /// <summary>The modelled issue thread (author, body, posted by Tamma?), oldest first.</summary>
    private static readonly ConcurrentQueue<(string Author, string Body, bool Tamma)> Thread = new();

    [SetUp]
    public void SetUp()
    {
        _api = new Api();
        _reEntry = new ReEntry();
        Thread.Clear();
        Stubs.Reset();
    }

    [TearDown]
    public void TearDown() => _api.Dispose();

    [Test]
    public async Task A_split_child_plans_with_its_scoped_triage_findings()
    {
        _reEntry.TriageFindings = """{"summary":"Findings from triage for this child"}""";
        await using var host = await HostAsync();
        await StartCycleAsync(host, triaged: true);

        await UntilAsync(() => Stubs.Calls.Any(c => c.Id == "plan-generation"), "planning with triage findings");

        Stubs.Invoked.Should().NotContain("ambiguity-scoring").And.NotContain("context-gathering");
        Stubs.Calls.First(c => c.Id == "plan-generation").Input["poSummary"].ToString()
            .Should().Contain("Findings from triage for this child");
    }

    [Test]
    public async Task A_clear_request_records_the_verdict_and_plans_without_asking()
    {
        Stubs.AmbiguityDecision = "proceed";
        await using var host = await HostAsync();
        await StartCycleAsync(host);

        await UntilAsync(() => Stubs.Invoked.Contains("plan-generation"), "planning started");

        Stubs.Invoked.Should().NotContain("document-lifecycle", "a clear request asks nothing");
        _api.IssueComments.Should().NotContain(c => c.Contains("Clarifying Questions"));
        var verdict = _api.Events(CycleEvents.AutomationVerdictRecorded).Should().ContainSingle().Subject;
        verdict.GetProperty("data").GetProperty("clarity").GetString().Should().Be(AutomationVerdict.ClarityClear);
        verdict.GetProperty("data").GetProperty("verdict").GetString().Should().Be(AutomationVerdict.AutomaticWithCheckpoints,
            "the cycle's merge gate always waits for a person");
        _api.GovernancePreviews.Should().BeEquivalentTo(AutomationVerdict.CycleDeliveryActions);
        _api.GovernanceCorrelationIds.Should().OnlyContain(c => c == null, "a preview opens no approval");
    }

    [Test]
    public async Task An_unclear_request_posts_questions_and_a_reply_on_the_issue_continues_to_planning_with_the_answers()
    {
        Stubs.AmbiguityDecision = "clarify";
        await using var host = await HostAsync();
        await StartCycleAsync(host);

        // The questions are posted on the issue, then the wait suspends.
        await UntilAsync(() => _api.IssueComments.Any(c => c.Contains("What is the target platform?")), "questions posted on the issue");
        var replyName = LifecycleBookmarks.ForIssueReply(Tenant.ToString(), Repo, Issue);
        await WaitForBookmarkAsync(host, b => b.Name == replyName, "the issue-reply wait");
        Stubs.Invoked.Should().NotContain("context-gathering", "nothing is planned while we wait for answers");

        // A person replies on the issue → the webhook path resumes the wait.
        var result = await IssueReplyResumeEndpoint.Resume(
            new IssueReplyResumeEndpoint.ResumeRequest(Tenant.ToString(), Repo, Issue, "It is a web app using OAuth2.", "alice"),
            host.GetRequiredService<IBookmarkStore>(), host.GetRequiredService<IWorkflowRuntime>(),
            NullLoggerFactory.Instance, CancellationToken.None);
        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(StatusCodes.Status200OK);

        await UntilAsync(() => Stubs.Invoked.Contains("plan-generation"), "planning started after the answers");

        // incorporate-answers saw the reply.
        Stubs.LifecycleActions.Should().Equal("clarify-requirements", "incorporate-answers");
        Stubs.IncorporationContext.Should().Contain("It is a web app using OAuth2.").And.Contain("alice");

        // Context gathering and planning got the clarified requirement.
        foreach (var stage in new[] { "context-gathering", "plan-generation" })
        {
            var input = Stubs.Calls.First(c => c.Id == stage).Input;
            input["workItemJson"].ToString().Should().Contain("web app with OAuth2", $"{stage} must plan from the clarified requirement");
        }

        var verdicts = _api.Events(CycleEvents.AutomationVerdictRecorded);
        verdicts.Select(v => v.GetProperty("data").GetProperty("clarity").GetString())
            .Should().Equal(AutomationVerdict.ClarityUnclear, AutomationVerdict.ClarityClarified);
        verdicts[0].GetProperty("data").GetProperty("verdict").GetString().Should().Be(AutomationVerdict.NeedsYouFirst);
        _api.Events(CycleEvents.ClarificationHandedOff).Should().BeEmpty();
    }

    [Test]
    public async Task No_answer_before_the_timeout_hands_the_issue_to_a_person()
    {
        Stubs.AmbiguityDecision = "clarify";
        await using var host = await HostAsync();
        await StartCycleAsync(host);

        var replyName = LifecycleBookmarks.ForIssueReply(Tenant.ToString(), Repo, Issue);
        var reply = await WaitForBookmarkAsync(host, b => b.Name == replyName, "the issue-reply wait");

        // Fire the wait's durable answer timer.
        var store = host.GetRequiredService<IBookmarkStore>();
        var timer = (await store.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = reply.WorkflowInstanceId }, CancellationToken.None))
            .Single(b => ResumeAt(b) is not null);
        var client = await host.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(reply.WorkflowInstanceId);
        await client.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = timer.Id });

        await UntilAsync(() => _api.CycleResults.Any(), "the cycle reported its outcome");

        _api.CycleResults.Should().Equal(new[] { "needsHuman" }, "an unanswered question is a hand-off, never a success");
        var handOff = Stubs.Calls.Where(c => c.Id == "update-issue-status")
            .Select(c => c.Input).Should().ContainSingle(i => i.ContainsKey("addLabels")
                && ((IEnumerable<object>)i["addLabels"]).Select(x => x.ToString()).Contains("needs-human")).Subject;
        handOff["message"].ToString().Should().Contain("answer");
        _api.Events(CycleEvents.ClarificationHandedOff).Single().GetProperty("data").GetProperty("status").GetString()
            .Should().Be("timed_out", "the hand-off reason is an outcome status, not an error detail");
        handOff["message"].ToString().Should().Contain("re-queue");
        Stubs.Invoked.Should().NotContain("context-gathering").And.NotContain("plan-generation");
        _api.Events("CYCLE.STEP_FAILED").Should().BeEmpty("a timeout is an honest hand-off, not an error");

        // The issue-reply path is gone: a late reply resumes nothing.
        (await store.FindManyAsync(new BookmarkFilter { Name = replyName }, CancellationToken.None)).Should().BeEmpty();
    }

    [Test]
    public async Task A_failed_hand_off_post_fails_the_cycle_loud()
    {
        Stubs.AmbiguityDecision = "clarify";
        Stubs.IssueUpdateSucceeds = false;
        await using var host = await HostAsync();
        await StartCycleAsync(host);

        var reply = await WaitForBookmarkAsync(host, b => b.Name == LifecycleBookmarks.ForIssueReply(Tenant.ToString(), Repo, Issue), "the wait");
        var store = host.GetRequiredService<IBookmarkStore>();
        var timer = (await store.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = reply.WorkflowInstanceId }, CancellationToken.None))
            .Single(b => ResumeAt(b) is not null);
        var client = await host.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(reply.WorkflowInstanceId);
        await client.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = timer.Id });

        await UntilAsync(() => _api.CycleResults.Any(), "the cycle reported its outcome");
        _api.CycleResults.Should().Equal(new[] { "error" });
        _api.Events("CYCLE.STEP_FAILED").Single().GetRawText().Should().Contain("clarification-handoff");
    }

    [Test]
    public async Task A_failed_post_of_the_questions_hands_off_at_once_instead_of_waiting_out_the_timeout()
    {
        Stubs.AmbiguityDecision = "clarify";
        _api.FailQuestionPosts = true;
        await using var host = await HostAsync();
        await StartCycleAsync(host);

        await UntilAsync(() => _api.CycleResults.Any(), "the cycle reported its outcome");

        _api.CycleResults.Should().Equal(new[] { "needsHuman" });
        var handOff = Stubs.Calls.Where(c => c.Id == "update-issue-status").Select(c => c.Input)
            .Should().ContainSingle(i => i.ContainsKey("addLabels")
                && ((IEnumerable<object>)i["addLabels"]).Select(x => x.ToString()).Contains("needs-human")).Subject;
        handOff["message"].ToString().Should().Contain("could not post");
        _api.Events("CLARIFY.QUESTIONS.DELIVERY_FAILED").Should().ContainSingle("the failed post is recorded");
        _api.Events("CLARIFY.QUESTIONS.DELIVERED").Should().BeEmpty();
        _api.Events(CycleEvents.ClarificationHandedOff).Single().GetRawText().Should().Contain("delivery_failed");
        Stubs.Invoked.Should().NotContain("context-gathering");
        Stubs.LifecycleActions.Should().Equal(new[] { "clarify-requirements" }, "no answers were incorporated");

        var store = host.GetRequiredService<IBookmarkStore>();
        (await store.FindManyAsync(new BookmarkFilter(), CancellationToken.None))
            .Should().NotContain(b => b.Name == LifecycleBookmarks.ForIssueReply(Tenant.ToString(), Repo, Issue),
                "no wait is armed for questions nobody can see");
    }

    [Test]
    public async Task A_failed_post_of_the_questions_and_of_the_hand_off_fails_the_cycle_loud()
    {
        Stubs.AmbiguityDecision = "clarify";
        _api.FailQuestionPosts = true;
        Stubs.IssueUpdateSucceeds = false;
        await using var host = await HostAsync();
        await StartCycleAsync(host);

        await UntilAsync(() => _api.CycleResults.Any(), "the cycle reported its outcome");
        _api.CycleResults.Should().Equal(new[] { "error" });
        _api.Events("CYCLE.STEP_FAILED").Single().GetRawText().Should().Contain("clarification-handoff");
        Stubs.Invoked.Should().NotContain("context-gathering");
    }

    // ── Re-queue after a hand-off: never wait on questions nobody can see ──

    private const string AcceptedQuestions = "{\"phase\":\"questions\",\"questions\":[\"What is the target platform?\",\"Which auth model is expected?\"]}";
    private const string UnresolvedResolution = "{\"phase\":\"resolution\",\"clarifiedRequirement\":\"a web app\"," +
        "\"questions\":[\"What is the target platform?\",\"Which auth model is expected?\"],\"remainingAmbiguities\":[\"auth model\"],\"resolved\":false}";

    [Test]
    public async Task Requeue_after_a_failed_post_posts_the_questions_again_and_then_waits()
    {
        // The questions doc was accepted on the first attempt, but the post failed. On re-queue
        // nothing on the issue answers them, so a fresh, visible round is posted before waiting.
        Stubs.AmbiguityDecision = "clarify";
        _reEntry.AcceptedClarification = AcceptedQuestions;
        await using var host = await HostAsync();
        await StartCycleAsync(host);

        await WaitForBookmarkAsync(host, b => b.Name == LifecycleBookmarks.ForIssueReply(Tenant.ToString(), Repo, Issue), "the wait");
        _api.AnswerReads.Should().BeGreaterThan(0, "replies posted while no wait was listening are read first");
        _api.IssueComments.Should().Contain(c => c.Contains("What is the target platform?"),
            "the questions are posted again before the wait is armed");
        Stubs.LifecycleActions.Should().BeEmpty("the accepted questions are re-used, not regenerated");

        var result = await IssueReplyResumeEndpoint.Resume(
            new IssueReplyResumeEndpoint.ResumeRequest(Tenant.ToString(), Repo, Issue, "It is a web app using OAuth2.", "alice"),
            host.GetRequiredService<IBookmarkStore>(), host.GetRequiredService<IWorkflowRuntime>(),
            NullLoggerFactory.Instance, CancellationToken.None);
        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(StatusCodes.Status200OK);
        await UntilAsync(() => Stubs.Invoked.Contains("plan-generation"), "planning after the answers");
    }

    [Test]
    public async Task Requeue_after_a_timeout_reads_the_answers_posted_since_and_plans_without_waiting()
    {
        Stubs.AmbiguityDecision = "clarify";
        _reEntry.AcceptedClarification = AcceptedQuestions;
        _api.IssueAnswers.Add(("alice", "It is a web app using OAuth2."));
        await using var host = await HostAsync();
        await StartCycleAsync(host);

        await UntilAsync(() => Stubs.Invoked.Contains("plan-generation"), "planning from the answers already on the issue");

        Stubs.LifecycleActions.Should().Equal("incorporate-answers");
        Stubs.IncorporationContext.Should().Contain("It is a web app using OAuth2.").And.Contain("alice");
        _api.IssueComments.Should().NotContain(c => c.Contains("Clarifying Questions"), "the answers are already there; nothing is asked again");
        var store = host.GetRequiredService<IBookmarkStore>();
        (await store.FindManyAsync(new BookmarkFilter { Name = LifecycleBookmarks.ForIssueReply(Tenant.ToString(), Repo, Issue) }, CancellationToken.None))
            .Should().BeEmpty("no wait is armed when the answers are already on the issue");
    }

    [Test]
    public async Task A_reply_posted_during_the_wait_that_never_resumed_it_is_used_on_requeue()
    {
        // The issue thread is modelled: the questions comment, a person's reply that never
        // reached the wait (no comment events), Tamma's timeout hand-off, then a re-queue.
        Stubs.AmbiguityDecision = "clarify";
        _api.ModelThread = true;

        // Attempt 1: ask, a reply lands on the issue but is not forwarded, the wait times out.
        await using (var a = await HostAsync())
        {
            await StartCycleAsync(a);
            var reply = await WaitForBookmarkAsync(a, b => b.Name == LifecycleBookmarks.ForIssueReply(Tenant.ToString(), Repo, Issue), "the wait");
            Thread.Enqueue(("alice", "It is a web app using OAuth2.", false));
            var store = a.GetRequiredService<IBookmarkStore>();
            var timer = (await store.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = reply.WorkflowInstanceId }, CancellationToken.None))
                .Single(b => ResumeAt(b) is not null);
            var client = await a.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(reply.WorkflowInstanceId);
            await client.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = timer.Id });
            await UntilAsync(() => _api.CycleResults.Any(), "the timeout hand-off");
        }
        _api.CycleResults.Should().Equal(new[] { "needsHuman" });
        Thread.Last().Tamma.Should().BeTrue("the hand-off comment is the last comment on the issue");
        Stubs.Invoked.Should().NotContain("plan-generation");

        // Attempt 2 (re-queue): the accepted questions are re-entered; the reply is read and used.
        Stubs.Reset();
        Stubs.AmbiguityDecision = "clarify";
        _reEntry.AcceptedClarification = AcceptedQuestions;
        await using var b = await HostAsync();
        await StartCycleAsync(b);
        await UntilAsync(() => Stubs.Invoked.Contains("plan-generation"), "planning from the reply posted during the wait");

        Stubs.LifecycleActions.Should().Equal("incorporate-answers");
        Stubs.IncorporationContext.Should().Contain("It is a web app using OAuth2.").And.Contain("alice");
    }

    [Test]
    public async Task Requeue_after_still_unclear_with_no_new_reply_asks_again_visibly_and_waits()
    {
        Stubs.AmbiguityDecision = "clarify";
        _reEntry.AcceptedClarification = UnresolvedResolution;
        await using var host = await HostAsync();
        await StartCycleAsync(host);

        await WaitForBookmarkAsync(host, b => b.Name == LifecycleBookmarks.ForIssueReply(Tenant.ToString(), Repo, Issue), "the wait");
        _api.IssueComments.Should().Contain(c => c.Contains("Which auth model is expected?"));
        Stubs.Invoked.Should().NotContain("context-gathering");
    }

    [Test]
    public async Task Requeue_with_an_unreadable_issue_asks_again_rather_than_waiting_silently()
    {
        Stubs.AmbiguityDecision = "clarify";
        _reEntry.AcceptedClarification = AcceptedQuestions;
        _api.FailAnswerReads = true;
        await using var host = await HostAsync();
        await StartCycleAsync(host);

        await WaitForBookmarkAsync(host, b => b.Name == LifecycleBookmarks.ForIssueReply(Tenant.ToString(), Repo, Issue), "the wait");
        _api.IssueComments.Should().Contain(c => c.Contains("What is the target platform?"));
    }

    [Test]
    public async Task Requeue_whose_repost_fails_hands_off_again_instead_of_waiting()
    {
        Stubs.AmbiguityDecision = "clarify";
        _reEntry.AcceptedClarification = AcceptedQuestions;
        _api.FailQuestionPosts = true;
        await using var host = await HostAsync();
        await StartCycleAsync(host);

        await UntilAsync(() => _api.CycleResults.Any(), "the cycle reported its outcome");
        _api.CycleResults.Should().Equal(new[] { "needsHuman" });
        _api.Events("CLARIFY.QUESTIONS.DELIVERY_FAILED").Should().ContainSingle();
    }

    [Test]
    public async Task An_ambiguity_scoring_failure_goes_to_the_loud_sink_and_never_plans()
    {
        Stubs.AmbiguityDecision = "";
        await using var host = await HostAsync();
        await StartCycleAsync(host);

        await UntilAsync(() => _api.CycleResults.Any(), "the cycle reported its outcome");
        _api.CycleResults.Should().Equal(new[] { "error" });
        _api.Events("CYCLE.STEP_FAILED").Single().GetRawText().Should().Contain("ambiguity-scoring");
        Stubs.Invoked.Should().NotContain("context-gathering");
    }

    // ════════════════════════════════════════════════════════════════════
    // Harness
    // ════════════════════════════════════════════════════════════════════

    private async Task<ServiceProvider> HostAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tamma:ApiUrl"] = "http://tamma.test",
            ["Engine:CallbackUrl"] = "http://engine.test",
            [TaskReEntryRegistration.ConfigKey] = "false",
        }).Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<IHttpClientFactory>(new SingleClientFactory(_api));
        services.AddSingleton(_ => new Tamma.Activities.LlmCall.TammaApiClient(
            new HttpClient(_api), NullLogger<Tamma.Activities.LlmCall.TammaApiClient>.Instance, config));
        services.AddSingleton<ILifecycleReEntryService>(_reEntry);

        services.AddElsa(elsa =>
        {
            elsa.AddActivitiesFrom<WaitForAgentRunActivity>();
            elsa.AddWorkflow<SingleIssueCycleWorkflow>();
            elsa.AddWorkflow<ClarifyingQuestionsWorkflow>();
            elsa.AddWorkflow<Stubs.AmbiguityScoring>();
            elsa.AddWorkflow<Stubs.DocumentLifecycle>();
            elsa.AddWorkflow<Stubs.ContextGathering>();
            elsa.AddWorkflow<Stubs.PlanGeneration>();
            elsa.AddWorkflow<Stubs.PlanReview>();
            elsa.AddWorkflow<Stubs.UpdateIssueStatus>();
            elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });

        var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IRegistriesPopulator>().PopulateAsync(CancellationToken.None);
        foreach (var hosted in provider.GetServices<IHostedService>())
            await hosted.StartAsync(CancellationToken.None);
        return provider;
    }

    private static async Task StartCycleAsync(IServiceProvider provider, bool triaged = false)
    {
        var client = await provider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync();
        await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId("single-issue-cycle"),
            Input = new Dictionary<string, object>
            {
                ["repository"] = Repo,
                ["issueNumber"] = Issue,
                ["tenantId"] = Tenant.ToString(),
                ["workItemJson"] = triaged
                    ? $$"""{"number":{{Issue}},"type":"issue","title":"Child","labels":["tamma:feature","tamma:auto"]}"""
                    : $"{{\"number\":{Issue},\"type\":\"feature\",\"title\":\"make it fast\"}}",
            },
        });
    }

    private static async Task<Elsa.Workflows.Runtime.Entities.StoredBookmark> WaitForBookmarkAsync(
        IServiceProvider provider, Func<Elsa.Workflows.Runtime.Entities.StoredBookmark, bool> match, string what)
    {
        var store = provider.GetRequiredService<IBookmarkStore>();
        Elsa.Workflows.Runtime.Entities.StoredBookmark? found = null;
        await UntilAsync(() =>
        {
            found = store.FindManyAsync(new BookmarkFilter(), CancellationToken.None).GetAwaiter().GetResult().FirstOrDefault(match);
            return found is not null;
        }, what);
        return found!;
    }

    private static DateTimeOffset? ResumeAt(Elsa.Workflows.Runtime.Entities.StoredBookmark b)
        => b.Payload?.GetType().GetProperty("ResumeAt")?.GetValue(b.Payload) switch
        {
            DateTimeOffset d => d,
            DateTime d => new DateTimeOffset(d, TimeSpan.Zero),
            _ => null,
        };

    private static async Task UntilAsync(Func<bool> condition, string what, int seconds = 30)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail($"Timed out after {seconds}s waiting for: {what}");
    }

    /// <summary>Plays Tamma.Api for every engine→API call.</summary>
    private sealed class Api : HttpMessageHandler
    {
        private readonly ConcurrentQueue<JsonElement> _events = new();
        public ConcurrentQueue<string> CycleResults { get; } = new();
        public ConcurrentQueue<string> IssueComments { get; } = new();
        public ConcurrentQueue<string> GovernancePreviews { get; } = new();
        public ConcurrentQueue<string?> GovernanceCorrelationIds { get; } = new();
        /// <summary>Make the git mediation refuse the clarifying-questions comment.</summary>
        public bool FailQuestionPosts { get; set; }
        /// <summary>Screened answers already on the issue (what the clarification-answers read returns).</summary>
        public List<(string Author, string Body)> IssueAnswers { get; } = new();
        public bool FailAnswerReads { get; set; }
        /// <summary>Serve clarification answers from the modelled thread, the way mediation
        /// selects them: people's comments after Tamma's latest clarify-round comment.</summary>
        public bool ModelThread { get; set; }
        public int AnswerReads;

        public List<JsonElement> Events(string type)
            => _events.Where(e => e.GetProperty("eventType").GetString() == type).ToList();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);

            if (path.EndsWith("/api/engine/events", StringComparison.Ordinal))
            {
                using var doc = JsonDocument.Parse(body);
                foreach (var e in doc.RootElement.GetProperty("events").EnumerateArray())
                    _events.Enqueue(e.Clone());
                return Json(HttpStatusCode.Created, new { ok = true });
            }
            if (path.EndsWith("/api/engine/cycle-result", StringComparison.Ordinal))
            {
                using var doc = JsonDocument.Parse(body);
                CycleResults.Enqueue(doc.RootElement.GetProperty("exitReason").GetString() ?? "");
            }
            if (path.EndsWith("/api/v1/governance/evaluate", StringComparison.Ordinal))
            {
                using var doc = JsonDocument.Parse(body);
                var action = doc.RootElement.GetProperty("action").GetString()!;
                GovernancePreviews.Enqueue(action);
                GovernanceCorrelationIds.Enqueue(doc.RootElement.TryGetProperty("correlationId", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null);
                return Json(HttpStatusCode.OK, new { outcome = "automated", action, enforced = true, autonomyLevel = 70, effectiveMinAutonomy = 50 });
            }
            if (request.Method == HttpMethod.Patch && path.Contains("/issues/", StringComparison.Ordinal))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String)
                {
                    if (FailQuestionPosts && b.GetString()!.Contains("Clarifying Questions", StringComparison.Ordinal))
                        return Json(HttpStatusCode.OK, new { success = false, failureReason = "permission denied" });
                    IssueComments.Enqueue(b.GetString()!);
                    Thread.Enqueue(("tamma", b.GetString()!, true));
                }
            }
            if (path.EndsWith("/clarification-answers", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref AnswerReads);
                if (FailAnswerReads)
                    return Json(HttpStatusCode.BadGateway, new { success = false, failureReason = "platform down" });
                if (ModelThread)
                {
                    var entries = Thread.ToList();
                    var anchor = entries.FindLastIndex(t => t.Tamma && TammaCommentMarker.IsClarifyAnchor(t.Body));
                    var since = anchor < 0 ? new List<(string Author, string Body, bool Tamma)>() : entries.Skip(anchor + 1).Where(t => !t.Tamma).ToList();
                    return Json(HttpStatusCode.OK, new
                    {
                        success = true,
                        comments = since.Select((t, i) => new { id = i + 1, body = t.Body, author = t.Author, createdAt = DateTime.UtcNow }),
                    });
                }
                return Json(HttpStatusCode.OK, new
                {
                    success = true,
                    comments = IssueAnswers.Select((a, i) => new { id = i + 1, body = a.Body, author = a.Author, createdAt = DateTime.UtcNow }),
                });
            }
            if (path.EndsWith("/capabilities", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, new { success = true, platformKind = "test", capabilities = Array.Empty<string>() });
            return Json(HttpStatusCode.OK, new { ok = true, success = true });
        }

        private static HttpResponseMessage Json(HttpStatusCode status, object body)
            => new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }

    /// <summary>The document store's view on re-queue: an accepted clarification document
    /// (questions, or an unresolved resolution) when set; a fresh run otherwise.</summary>
    private sealed class ReEntry : ILifecycleReEntryService
    {
        private static readonly Guid DocId = Guid.Parse("0c0c0c0c-1111-2222-3333-444444444444");
        private static readonly Guid FindingsId = Guid.Parse("0c0c0c0c-1111-2222-3333-555555555555");
        public string? AcceptedClarification { get; set; }
        public string? TriageFindings { get; set; }

        public Task<LifecycleResumePosition> ReconstructAsync(Guid? tenantId, string issueId, string documentTypeKey, CancellationToken ct)
            => Task.FromResult(documentTypeKey == "clarification" && AcceptedClarification is not null
                ? new LifecycleResumePosition
                {
                    DocumentTypeKey = documentTypeKey,
                    ResumeAt = LifecycleResumeStage.Complete,
                    ExistingDocumentId = DocId,
                    Basis = "accepted clarification on the issue",
                }
                : documentTypeKey == "findings" && issueId == $"{Repo}#{Issue}#triage-context"
                    && tenantId == Tenant && TriageFindings is not null
                    ? new LifecycleResumePosition
                    {
                        DocumentTypeKey = documentTypeKey,
                        ResumeAt = LifecycleResumeStage.Complete,
                        ExistingDocumentId = FindingsId,
                        Basis = "accepted triage findings",
                    }
                    : LifecycleResumePosition.Fresh(documentTypeKey, "fresh"));

        public Task<DocumentEnvelope?> GetDocumentBodyAsync(Guid? tenantId, Guid documentId, CancellationToken ct)
        {
            var findings = documentId == FindingsId;
            var json = findings ? TriageFindings : AcceptedClarification;
            return Task.FromResult<DocumentEnvelope?>(json is null ? null : new DocumentEnvelope
            {
                Id = documentId,
                Type = findings ? "findings" : "clarification",
                SchemaVersion = 1,
                IssueId = $"{Repo}#{Issue}",
                CorrelationId = $"{Repo}#{Issue}",
                ProducedBy = DocumentProducer.Create("product_owner", "clarify-requirements", "clarifying-questions"),
                State = DocumentState.Accepted,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                Payload = JsonDocument.Parse(json).RootElement.Clone(),
            });
        }
    }

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    // ── stub children ────────────────────────────────────────────────

    private static class Stubs
    {
        public static readonly ConcurrentBag<string> Invoked = new();
        public static readonly ConcurrentQueue<(string Id, IDictionary<string, object> Input)> Calls = new();
        public static readonly ConcurrentQueue<string> LifecycleActionQueue = new();
        public static string AmbiguityDecision = "proceed";
        public static bool IssueUpdateSucceeds = true;
        public static string IncorporationContext = "";
        public static List<string> LifecycleActions => LifecycleActionQueue.ToList();

        private const string Questions = "{\"phase\":\"questions\",\"questions\":[\"What is the target platform?\",\"Which auth model is expected?\"]}";
        private const string Resolution = "{\"phase\":\"resolution\",\"clarifiedRequirement\":\"web app with OAuth2\"," +
            "\"questions\":[\"What is the target platform?\",\"Which auth model is expected?\"]," +
            "\"resolutions\":[{\"questionId\":\"Q-1\",\"requirement\":\"web\"}],\"remainingAmbiguities\":[],\"resolved\":true}";

        public static void Reset()
        {
            Invoked.Clear();
            Calls.Clear();
            LifecycleActionQueue.Clear();
            AmbiguityDecision = "proceed";
            IssueUpdateSucceeds = true;
            IncorporationContext = "";
        }

        public abstract class Stub : WorkflowBase
        {
            protected abstract string Id { get; }
            protected virtual Dictionary<string, Func<Elsa.Expressions.Models.ExpressionExecutionContext, object>> Outputs
                => new() { ["success"] = _ => true };

            protected override void Build(IWorkflowBuilder builder)
            {
                builder.DefinitionId = Id;
                var seq = new Sequence();
                seq.Activities.Add(new Record(Id));
                foreach (var (key, value) in Outputs)
                    seq.Activities.Add(new SetOutput { OutputName = new(key), OutputValue = new(ctx => value(ctx)) });
                builder.Root = seq;
            }
        }

        private sealed class Record(string id) : CodeActivity
        {
            protected override void Execute(ActivityExecutionContext context)
            {
                Invoked.Add(id);
                var input = new Dictionary<string, object>(context.WorkflowExecutionContext.Input);
                Calls.Enqueue((id, input));
                if (id == "update-issue-status" && input.TryGetValue("message", out var msg) && msg is not null)
                    Thread.Enqueue(("tamma", msg.ToString()!, true));
                if (id == "document-lifecycle")
                {
                    var action = input.TryGetValue("producerAction", out var a) ? a?.ToString() ?? "" : "";
                    LifecycleActionQueue.Enqueue(action);
                    if (action == "incorporate-answers")
                    {
                        using var vars = JsonDocument.Parse(input["producerVariablesJson"].ToString()!);
                        IncorporationContext = vars.RootElement.GetProperty("contextFindings").GetString() ?? "";
                    }
                }
            }
        }

        public class AmbiguityScoring : Stub
        {
            protected override string Id => "ambiguity-scoring";
            protected override Dictionary<string, Func<Elsa.Expressions.Models.ExpressionExecutionContext, object>> Outputs => new()
            {
                ["status"] = _ => AmbiguityDecision == "" ? "failed" : "scored",
                ["decision"] = _ => AmbiguityDecision,
                ["score"] = _ => AmbiguityDecision == "clarify" ? 0.9 : 0.2,
                ["threshold"] = _ => 0.7,
                ["assessment"] = _ => "{\"score\":0.9,\"ambiguities\":[\"platform unknown\"]}",
            };
        }

        /// <summary>Answers both clarification runs: questions for Run A, the resolution for Run B.</summary>
        public class DocumentLifecycle : Stub
        {
            protected override string Id => "document-lifecycle";
            protected override Dictionary<string, Func<Elsa.Expressions.Models.ExpressionExecutionContext, object>> Outputs => new()
            {
                ["status"] = _ => "accepted",
                ["documentId"] = _ => Guid.NewGuid().ToString(),
                ["documentJson"] = ctx => ctx.GetInput<string>("producerAction") == "incorporate-answers" ? Resolution : Questions,
            };
        }

        public class ContextGathering : Stub
        {
            protected override string Id => "context-gathering";
            protected override Dictionary<string, Func<Elsa.Expressions.Models.ExpressionExecutionContext, object>> Outputs => new()
            { ["summary"] = _ => "context", ["contextIds"] = _ => "[\"c1\"]" };
        }

        public class PlanGeneration : Stub
        {
            protected override string Id => "plan-generation";
            protected override Dictionary<string, Func<Elsa.Expressions.Models.ExpressionExecutionContext, object>> Outputs => new()
            { ["planJson"] = _ => "{\"plan\":1}" };
        }

        /// <summary>Ends the run at a human hand-off right after planning (the tests stop there).</summary>
        public class PlanReview : Stub
        {
            protected override string Id => "plan-review";
            protected override Dictionary<string, Func<Elsa.Expressions.Models.ExpressionExecutionContext, object>> Outputs => new()
            { ["decision"] = _ => "needsHuman" };
        }

        public class UpdateIssueStatus : Stub
        {
            protected override string Id => "update-issue-status";
            protected override Dictionary<string, Func<Elsa.Expressions.Models.ExpressionExecutionContext, object>> Outputs => new()
            { ["success"] = _ => IssueUpdateSucceeds };
        }
    }
}
