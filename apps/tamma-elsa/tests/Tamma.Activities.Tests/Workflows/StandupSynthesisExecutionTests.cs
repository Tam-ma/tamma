using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Runtime;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.Core;
using Tamma.Activities.Documents;
using Tamma.Activities.Standup;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Channels;
using Tamma.Core.Documents.Policy;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Endpoints;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 41-7 — the REAL <see cref="StandupSynthesisWorkflow"/> dispatching the REAL
/// <see cref="DocumentLifecycleWorkflow"/>; only the event window, the model call, the review and the
/// document store's read are stubbed.
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(ElsaRuntimeHarness.Category)]
public class StandupSynthesisExecutionTests
{
    private const string Tenant = "41074107-4107-4107-4107-410741074107";
    private const string Repo = "acme/shop";
    private const string WindowStart = "2026-12-14T00:00:00Z";
    private const string WindowEnd = "2026-12-15T00:00:00Z";
    private const string Key = "acme/shop#standup@2026-12-14T00:00:00.0000000Z..2026-12-15T00:00:00.0000000Z";
    private const string Ev1 = "0193c0de-4107-7000-8000-000000000001";
    private const string Ev2 = "0193c0de-4107-7000-8000-000000000002";
    private static readonly Guid AcceptedDigestId = Guid.Parse("0d0d0d0d-4107-4107-4107-000000000001");

    public enum WindowMode { TwoEvents, Empty, ReadFails, CutShortEmpty }

    /// <summary>What the stored accepted digest looks like on a re-run.</summary>
    public enum StoredMode { Digest, Missing, EmptyBody }

    private static WindowMode Window = WindowMode.TwoEvents;
    private static bool DigestAlreadyAccepted;
    private static StoredMode Stored = StoredMode.Digest;
    private static bool ReEntryReadFails;
    private static string? OpenSession;
    private static bool OpenReadFails;
    private static int WindowReads;

    // Cites the window as a whole, not an event in it: CITATION_UNANCHORED.
    private const string UnanchoredDigest =
        """{"topic":"standup","summary":"PR merged, issue blocked","findings":[{"title":"Issue #7 blocked on CI","summary":"CI is red","relevance":0.9,"confidence":0.8,"citations":["the window"]}],"overallConfidence":0.8}""";

    private const string Digest =
        $$$"""{"topic":"standup","summary":"PR merged, issue blocked","findings":[{"title":"PR #12 merged","summary":"done","relevance":0.5,"confidence":0.9,"citations":["{{{Ev1}}}"]},{"title":"Issue #7 blocked on CI","summary":"CI is red","relevance":0.9,"confidence":0.8,"citations":["{{{Ev2}}}"],"blocker":{"owningRole":"developer","issueId":"acme/shop#7"}}],"overallConfidence":0.8}""";

    private const string ApproveReview =
        """{"subject":{"kind":"document","documentId":"0192a8b0-1111-7abc-8def-000000000001","documentType":"findings"},"decision":"approve","summary":"clear","issues":[]}""";

    private static readonly ConcurrentQueue<string> Llm = new();
    private static readonly ConcurrentQueue<string> LlmVariables = new();
    private static readonly ConcurrentQueue<string> LlmIssueIds = new();
    private static readonly ConcurrentQueue<string> Reviews = new();

    [SetUp]
    public void SetUp()
    {
        Llm.Clear();
        LlmVariables.Clear();
        LlmIssueIds.Clear();
        Reviews.Clear();
        Window = WindowMode.TwoEvents;
        DigestAlreadyAccepted = false;
        Stored = StoredMode.Digest;
        ReEntryReadFails = false;
        OpenSession = null;
        OpenReadFails = false;
        WindowReads = 0;
    }

    [Test]
    public async Task AnUnanchoredDigest_IsRepaired_ThenAccepted_AndEachBlockerIsFlaggedOnce()
    {
        Llm.Enqueue(UnanchoredDigest);
        Llm.Enqueue(Digest);
        for (var i = 0; i < 4; i++) Reviews.Enqueue(ApproveReview);
        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(capture, publisher);

        var runId = await StartAsync(provider);

        await ElsaRuntimeHarness.UntilAsync(() => publisher.Last is not null, "the digest acceptance request", TimeSpan.FromSeconds(30));
        await DecideAsync(provider, publisher.Last!.DecisionSessionId, """{"kind":"accept"}""");

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("completed");
        state.Output["findingCount"].Should().Be(2);
        state.Output["blockerCount"].Should().Be(1);
        state.Output["eventCount"].Should().Be(2);
        publisher.Count.Should().Be(1, "AC4b — accepting the digest goes through exactly one acceptance request");

        LlmIssueIds.Should().OnlyContain(id => id == Key, "the digest keys on the repository and the window");
        LlmVariables.Should().HaveCount(2, "the unanchored digest failed CITATION_UNANCHORED and was repaired once");
        LlmVariables.First().Should().Contain(Ev1).And.Contain(Ev2);
        LlmVariables.Last().Should().Contain("cites no event from the reported window",
            "the repair notes reach the template's repairNotes carrier");

        var events = capture.Events();
        events.Select(e => e.Type).Should().ContainInOrder(
            StandupEvents.Started, StandupEvents.BlockerFlagged, StandupEvents.Digest);
        events.Count(e => e.Type == StandupEvents.BlockerFlagged).Should().Be(1);
        events.Select(e => e.Type).Should().NotContain(StandupEvents.Failed);
        var blocker = events.Single(e => e.Type == StandupEvents.BlockerFlagged).Body;
        blocker.Should().Contain("\"developer\"").And.Contain(Ev2).And.Contain("acme/shop#7");
    }

    /// <summary>
    /// Review finding 7 (AC4b) — the digest's acceptance request goes through the REAL publisher and the
    /// REAL engine outbox route, and is stored for the run's tenant, so the Orchestrator of that tenant
    /// gets it. Accepting it finishes the run.
    /// </summary>
    [Test]
    public async Task TheDigestAcceptanceRequest_IsStoredForTheRunsTenant_AndItsDecisionFinishesTheRun()
    {
        Llm.Enqueue(Digest);
        for (var i = 0; i < 2; i++) Reviews.Enqueue(ApproveReview);
        var api = new AcceptanceRequestDeliveryTests.FakeApi();
        await using var provider = await BuildHostAsync(api, publisher: null);

        var runId = await StartAsync(provider);
        await ElsaRuntimeHarness.UntilAsync(() => api.Store.Rows.Any(), "the stored digest acceptance request", TimeSpan.FromSeconds(30));

        var row = api.Store.Rows.Single();
        row.TenantId.Should().Be(Guid.Parse(Tenant), "the request is stored for the run's tenant");
        row.Audience.Should().Be("orchestrator");
        row.Kind.Should().Be(ChannelMessageKinds.AcceptanceRequest);
        api.TenantHeaders.Should().Equal(Tenant);
        await ElsaRuntimeHarness.UntilAsync(() => api.Notifier.Woken > 0, "the Orchestrator wake-up", TimeSpan.FromSeconds(30));

        await DecideAsync(provider, row.DecisionSessionId!.Value, """{"kind":"accept"}""");

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("completed");
        state.Output["blockerCount"].Should().Be(1);
        api.EventTypes().Should().Contain(ApprovalEvents.Requested).And.Contain(StandupEvents.Digest)
            .And.NotContain(ApprovalEvents.RequestFailed).And.NotContain(StandupEvents.Failed);
        api.Notifier.Woken.Should().Be(1, "the Orchestrator is asked once");
    }

    [Test]
    public async Task AnEmptyWindow_IsSkipped_WithoutAModelCall()
    {
        Window = WindowMode.Empty;
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher());

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, await StartAsync(provider), TimeSpan.FromSeconds(30));

        state.Output["status"].Should().Be("skipped");
        ((string)state.Output["error"]).Should().BeEmpty();
        LlmVariables.Should().BeEmpty();
        capture.Events().Select(e => e.Type).Should().Contain(StandupEvents.Skipped)
            .And.NotContain(StandupEvents.Digest).And.NotContain(StandupEvents.Failed);
    }

    [Test]
    public async Task AFailedWindowRead_EndsFailed_Loudly_NotAsAQuietDay()
    {
        Window = WindowMode.ReadFails;
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher());

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, await StartAsync(provider), TimeSpan.FromSeconds(30));

        state.Output["status"].Should().Be("failed");
        ((string)state.Output["error"]).Should().Contain("could not be read").And.Contain("event query is down");
        LlmVariables.Should().BeEmpty();
        capture.Events().Select(e => e.Type).Should().Contain(StandupEvents.Failed).And.NotContain(StandupEvents.Skipped);
    }

    [Test]
    public async Task AnAcceptedWindow_IsReRead_WithoutAWindowRead_ModelCall_OrNewEvents()
    {
        DigestAlreadyAccepted = true;
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher());

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, await StartAsync(provider), TimeSpan.FromSeconds(30));

        state.Output["status"].Should().Be("completed");
        state.Output["documentId"].Should().Be(AcceptedDigestId.ToString());
        WindowReads.Should().Be(0);
        LlmVariables.Should().BeEmpty();
        capture.Events().Select(e => e.Type).Should().NotContain(StandupEvents.Started)
            .And.NotContain(StandupEvents.Digest).And.NotContain(StandupEvents.BlockerFlagged);
    }

    // ── review of #757 ───────────────────────────────────────────────

    [Test]
    public async Task AnAcceptedReRun_ReportsTheDigestsBlockers_AndRecordsOneReEntry()
    {
        DigestAlreadyAccepted = true;
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher());

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, await StartAsync(provider), TimeSpan.FromSeconds(30));

        state.Output["status"].Should().Be("completed");
        state.Output["findingCount"].Should().Be(2);
        state.Output["blockerCount"].Should().Be(1, "the stored digest flags one blocker");
        capture.Events().Count(e => e.Type == "DOCUMENT.REENTERED").Should().Be(1,
            "the re-run reads the stored digest; it does not run the lifecycle a second time");
    }

    [TestCase(StoredMode.Missing)]
    [TestCase(StoredMode.EmptyBody)]
    public async Task AnAcceptedReRun_WithNoStoredBody_EndsFailed_NotCompleted(StoredMode mode)
    {
        DigestAlreadyAccepted = true;
        Stored = mode;
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher());

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, await StartAsync(provider), TimeSpan.FromSeconds(30));

        state.Output["status"].Should().Be("failed");
        ((string)state.Output["error"]).Should().Contain("accepted digest");
        state.Output["digestJson"].Should().Be("{}");
        capture.Events().Select(e => e.Type).Should().Contain(StandupEvents.Failed);
    }

    [Test]
    public async Task AReRunWhileTheFirstDigestIsPending_WritesNothing_AndSaysWhichSessionIsWaiting()
    {
        OpenSession = "5e551011-0000-4000-8000-000000000001";
        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(capture, publisher);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, await StartAsync(provider), TimeSpan.FromSeconds(30));

        state.Output["status"].Should().Be("pending");
        state.Output["pendingDecisionSessionId"].Should().Be(OpenSession);
        LlmVariables.Should().BeEmpty("no second digest is written");
        publisher.Count.Should().Be(0, "no second acceptance request is sent");
        WindowReads.Should().Be(0);
        var skipped = capture.Events().Single(e => e.Type == StandupEvents.Skipped).Body;
        skipped.Should().Contain("decision-pending").And.Contain(OpenSession);
        capture.Events().Select(e => e.Type).Should().NotContain(StandupEvents.Started);
    }

    [Test]
    public async Task AReRunAfterARejection_IsANewAttempt()
    {
        // A rejected (or expired, or undelivered) request is closed: the reader reports no open
        // session, and the window is synthesised again on purpose.
        OpenSession = null;
        Llm.Enqueue(Digest);
        Reviews.Enqueue(ApproveReview);
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(new CapturingHandler(), publisher);

        await StartAsync(provider);

        await ElsaRuntimeHarness.UntilAsync(() => publisher.Last is not null, "the new digest's acceptance request", TimeSpan.FromSeconds(30));
        LlmVariables.Should().HaveCount(1);
    }

    [Test]
    public async Task AFailedOpenDecisionRead_EndsFailed_BeforeAnyModelCall()
    {
        OpenReadFails = true;
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher());

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, await StartAsync(provider), TimeSpan.FromSeconds(30));

        state.Output["status"].Should().Be("failed");
        ((string)state.Output["error"]).Should().Contain("decisions api down");
        LlmVariables.Should().BeEmpty();
        capture.Events().Select(e => e.Type).Should().Contain(StandupEvents.Failed);
    }

    [Test]
    public async Task AFailedReEntryRead_EndsFailed_WithTheFailedEvent()
    {
        ReEntryReadFails = true;
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher());

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, await StartAsync(provider), TimeSpan.FromSeconds(30));

        state.Output["status"].Should().Be("failed");
        ((string)state.Output["error"]).Should().Contain("document lookup HTTP 503");
        capture.Events().Select(e => e.Type).Should().Contain(StandupEvents.Failed).And.NotContain(StandupEvents.Started);
    }

    [Test]
    public async Task AReadCutShortBeforeAnyEvent_EndsFailed_NeverSkipped()
    {
        Window = WindowMode.CutShortEmpty;
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher());

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, await StartAsync(provider), TimeSpan.FromSeconds(30));

        state.Output["status"].Should().Be("failed");
        ((string)state.Output["error"]).Should().Contain("cut short");
        capture.Events().Select(e => e.Type).Should().Contain(StandupEvents.Failed).And.NotContain(StandupEvents.Skipped);
        LlmVariables.Should().BeEmpty();
    }

    [TestCase("", "", "repository")]
    [TestCase(Repo, "2026-12-15T00:00:00Z|2026-12-14T00:00:00Z", "before")]
    public async Task ABadInput_EndsFailed_BeforeAnyRead(string repo, string window, string reason)
    {
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher());
        var parts = window.Split('|');

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider,
            await StartAsync(provider, repo, parts.Length == 2 ? parts[0] : null, parts.Length == 2 ? parts[1] : null),
            TimeSpan.FromSeconds(30));

        state.Output["status"].Should().Be("failed");
        ((string)state.Output["error"]).Should().Contain(reason);
        WindowReads.Should().Be(0);
        capture.Events().Select(e => e.Type).Should().Contain(StandupEvents.Failed).And.NotContain(StandupEvents.Started);
    }

    // ── harness ──────────────────────────────────────────────────────

    private static async Task<string> StartAsync(
        IServiceProvider provider, string repo = Repo, string? start = WindowStart, string? end = WindowEnd)
    {
        var input = new Dictionary<string, object> { ["repository"] = repo, ["tenantId"] = Tenant };
        if (start is not null) input["windowStartUtc"] = start;
        if (end is not null) input["windowEndUtc"] = end;

        var client = await provider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync();
        var run = await client.CreateAndRunInstanceAsync(new Elsa.Workflows.Runtime.Messages.CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = Elsa.Workflows.Models.WorkflowDefinitionHandle.ByDefinitionId(StandupSynthesisWorkflow.DefinitionId),
            Input = input,
        });
        return run.WorkflowInstanceId;
    }

    private static async Task DecideAsync(IServiceProvider provider, Guid session, string decisionJson)
    {
        await ElsaRuntimeHarness.WaitForDecisionBookmarkAsync(provider, session);
        await DocumentDecisionResumeEndpoint.Resume(
            new DocumentDecisionResumeEndpoint.ResumeRequest(
                SessionId: session,
                TenantId: Tenant,
                DecisionJson: decisionJson,
                Feedback: null,
                DeciderId: null,
                DeciderDisplay: null,
                Channel: "orchestrator",
                RulesReference: "system-default@1"),
            provider.GetRequiredService<IBookmarkStore>(),
            provider.GetRequiredService<IWorkflowRuntime>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>(),
            provider.GetRequiredService<Elsa.KeyValues.Contracts.IKeyValueStore>(),
            CancellationToken.None);
    }

    /// <param name="publisher">A fake publisher, or null for the production one (it posts to <paramref name="capture"/>).</param>
    private static async Task<ServiceProvider> BuildHostAsync(HttpMessageHandler capture, CapturingPublisher? publisher)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (publisher is not null)
        {
            services.AddSingleton(publisher);
            services.AddSingleton<IAcceptanceRequestPublisher>(publisher);
        }
        else
        {
            // The production publisher, as the engine host registers it, with no retry wait.
            services.AddSingleton(sp => new EngineChannelPublisher(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<ILogger<EngineChannelPublisher>>(),
                retryDelay: TimeSpan.Zero));
            services.AddSingleton<IAcceptanceRequestPublisher>(sp => sp.GetRequiredService<EngineChannelPublisher>());
        }
        services.AddSingleton<ILifecycleReEntryService, Store>();
        services.AddSingleton<IEventWindowReader, StubWindow>();

        // The decision resume endpoint keeps early answers in Elsa's key-value store; in memory here.
        services.AddSingleton<Elsa.Common.Services.MemoryStore<Elsa.KeyValues.Entities.SerializedKeyValuePair>>();
        services.AddElsa(elsa =>
        {
            elsa.Configure<Elsa.KeyValues.Features.KeyValueFeature>();
            elsa.UseWorkflowRuntime();
            elsa.AddActivitiesFrom<EmitDocumentEventActivity>();
            elsa.AddWorkflow<StandupSynthesisWorkflow>();
            elsa.AddWorkflow<DocumentLifecycleWorkflow>();
            elsa.AddWorkflow<StubLlmCallWorkflow>();
            elsa.AddWorkflow<StubDocumentReviewWorkflow>();
            elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Tamma:ApiUrl"] = "http://tamma.test",
                ["Engine:CallbackUrl"] = "http://engine.test",
            })
            .Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton(_ => new Tamma.Activities.LlmCall.TammaApiClient(
            new HttpClient(capture) { BaseAddress = new Uri("http://tamma.test") },
            NullLogger<Tamma.Activities.LlmCall.TammaApiClient>.Instance,
            config));

        var provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(provider);
        return provider;
    }

    private sealed class StubWindow : IEventWindowReader
    {
        public Task<EventWindow> ReadAsync(Guid tenantId, string repository, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
        {
            Interlocked.Increment(ref WindowReads);
            if (Window == WindowMode.ReadFails) throw new HttpRequestException("the event query is down");
            var events = Window is WindowMode.Empty or WindowMode.CutShortEmpty
                ? Array.Empty<WindowEvent>()
                : new[]
                {
                    new WindowEvent(1, Ev1, "PR.MERGED.SUCCESS", from.AddHours(9), "acme/shop#12", "PR #12 merged"),
                    new WindowEvent(2, Ev2, "CI.RUN.FAILED", from.AddHours(10), "acme/shop#7", "CI red on #7"),
                };
            return Task.FromResult(new EventWindow(events, Window == WindowMode.CutShortEmpty));
        }

        public Task<string?> FindOpenDecisionAsync(Guid tenantId, string correlationId, CancellationToken ct)
        {
            if (OpenReadFails) throw new HttpRequestException("the decisions api down");
            return Task.FromResult(correlationId == Key ? OpenSession : null);
        }
    }

    /// <summary>Fresh everywhere, unless the window's digest is already accepted.</summary>
    private sealed class Store : ILifecycleReEntryService
    {
        public Task<LifecycleResumePosition> ReconstructAsync(Guid? tenantId, string issueId, string documentTypeKey, CancellationToken ct)
            => ReEntryReadFails && issueId == Key
                ? throw new InvalidOperationException("document lookup HTTP 503")
                : Task.FromResult(DigestAlreadyAccepted && issueId == Key && documentTypeKey == "findings"
                ? new LifecycleResumePosition
                {
                    DocumentTypeKey = documentTypeKey,
                    ResumeAt = LifecycleResumeStage.Complete,
                    ExistingDocumentId = AcceptedDigestId,
                    Basis = "accepted findings",
                }
                : LifecycleResumePosition.Fresh(documentTypeKey, "fresh"));

        public Task<DocumentEnvelope?> GetDocumentBodyAsync(Guid? tenantId, Guid documentId, CancellationToken ct)
            => Task.FromResult<DocumentEnvelope?>(documentId != AcceptedDigestId || Stored == StoredMode.Missing ? null : new DocumentEnvelope
            {
                Id = documentId,
                Type = "findings",
                SchemaVersion = 1,
                IssueId = Key,
                CorrelationId = Key,
                ProducedBy = DocumentProducer.Create("scrum_master", "synthesize-standup", "standup-synthesis"),
                State = DocumentState.Accepted,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                Payload = JsonDocument.Parse(Stored == StoredMode.EmptyBody ? "{}" : Digest).RootElement.Clone(),
            });
    }

    public class StubLlmCallWorkflow : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = "llm-call";
            builder.Root = new Sequence
            {
                Activities =
                {
                    new SetOutput { Id = "OutSuccess", OutputName = new("success"), OutputValue = new(ctx =>
                    {
                        LlmVariables.Enqueue(JsonSerializer.Serialize(ctx.GetInput<object>("variables")));
                        LlmIssueIds.Enqueue(ctx.GetInput<string>("issueId") ?? "");
                        return (object)true;
                    }) },
                    new SetOutput { Id = "OutResponse", OutputName = new("llmResponse"),
                        OutputValue = new(_ => (object)(Llm.TryDequeue(out var v) ? v : "{}")) },
                },
            };
        }
    }

    public class StubDocumentReviewWorkflow : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = "document-review";
            builder.Root = new Sequence
            {
                Activities =
                {
                    new SetOutput { Id = "OutSuccess", OutputName = new("success"), OutputValue = new(_ => (object)true) },
                    new SetOutput { Id = "OutReview", OutputName = new("reviewJson"),
                        OutputValue = new(_ => (object)(Reviews.TryDequeue(out var v) ? v : "{}")) },
                },
            };
        }
    }

    private sealed class CapturingPublisher : IAcceptanceRequestPublisher
    {
        private readonly ConcurrentQueue<AcceptanceRequest> _requests = new();
        public AcceptanceRequest? Last => _requests.LastOrDefault();
        public int Count => _requests.Count;

        public Task PublishAsync(AcceptanceRequest request, CancellationToken ct)
        {
            _requests.Enqueue(request);
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly List<string> _bodies = new();

        public List<(string? Type, string Body)> Events()
        {
            lock (_bodies)
                return ElsaRuntimeHarness.EventsIn(_bodies)
                    .Select(e => (e.GetProperty("eventType").GetString(), e.GetRawText())).ToList();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Tamma.Activities.Tests.Workflows.TenantRulesRoute.SystemDefault(request) is { } tenantRules) return tenantRules;
            var body = request.Content is not null ? await request.Content.ReadAsStringAsync(ct) : "";
            if (body.Length > 0) lock (_bodies) _bodies.Add(body);
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("{\"ok\":true,\"persisted\":1}", Encoding.UTF8, "application/json"),
            };
        }
    }
}
