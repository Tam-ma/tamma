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
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.Core;
using Tamma.Activities.Documents;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Endpoints;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 41-14 — the REAL <see cref="ExploratoryCharterWorkflow"/> dispatching the REAL
/// <see cref="DocumentLifecycleWorkflow"/>; only the model call, the review and the document
/// store's read are stubbed.
/// <list type="bullet">
///   <item><description>AC1: an empty charter (no areas) fails validation (EMPTY_FINDINGS) and is
///     repaired; the repaired charter is accepted. An accepted research report under the bare issue
///     id does not short-circuit the charter, because the charter keys on its own scoped id.</description></item>
///   <item><description>Bounded wait: a charter nobody decides on ends <c>decision-expired</c> with a
///     loud <c>EXPLORATORY.CHARTER.FAILED</c>.</description></item>
/// </list>
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(ElsaRuntimeHarness.Category)]
public class ExploratoryCharterExecutionTests
{
    private const string Tenant = "41144114-4114-4114-4114-411441144114";
    private const string BaseIssueId = "acme/shop#7";
    private static readonly Guid TestPlanId = Guid.Parse("0c0c0c0c-4114-4114-4114-000000000001");
    private static readonly Guid ResearchId = Guid.Parse("0c0c0c0c-4114-4114-4114-000000000002");
    private static readonly Guid DraftCharterId = Guid.Parse("0c0c0c0c-4114-4114-4114-000000000003");

    public enum StoreMode
    {
        /// <summary>An accepted test plan; the charter starts fresh.</summary>
        Fresh,
        /// <summary>A charter draft crashed before review: the run re-enters at Review.</summary>
        ReEntryAtReview,
        /// <summary>The test-plan read throws (the store is down).</summary>
        TestPlanReadFails,
        /// <summary>The acceptance-criteria read throws.</summary>
        CriteriaReadFails,
    }

    private static StoreMode Mode = StoreMode.Fresh;

    private const string RequestChangesReview =
        """{"subject":{"kind":"document","documentId":"0192a8b0-1111-7abc-8def-000000000001","documentType":"findings"},"decision":"request-changes","summary":"please revise","issues":[{"severity":"major","category":"clarity","description":"name the risky inputs","suggestedFix":"add an area"}]}""";

    private const string AcceptedTestPlan =
        """{"scope":"CSV export","riskAreas":[{"name":"encoding","rank":1,"rationale":"non-ASCII names"}],"strategyLines":[{"description":"export round-trip","coverageTarget":"all columns","riskAreaRef":"encoding"}],"environments":["ci"],"entryCriteria":["merged"],"exitCriteria":["green"]}""";

    private const string ResearchReport =
        """{"topic":"csv libraries","summary":"use the built-in writer","findings":[{"title":"built-in writer","summary":"enough","relevance":0.8,"confidence":0.8,"citations":["docs"]}],"overallConfidence":0.8}""";

    // No areas at all: EMPTY_FINDINGS.
    private const string EmptyCharter =
        """{"topic":"Explore CSV export","summary":"Charter only: no session has been run.","findings":[],"overallConfidence":0.5}""";

    private const string Charter =
        """{"topic":"Explore CSV export","summary":"60 minutes on the export endpoint. Charter only: no session has been run.","findings":[{"title":"Quotes, commas and line breaks in cells","summary":"Try cells that mix all three.","relevance":0.9,"confidence":0.7,"citations":["test plan: export round-trip"]}],"overallConfidence":0.7}""";

    private const string ApproveReview =
        """{"subject":{"kind":"document","documentId":"0192a8b0-1111-7abc-8def-000000000001","documentType":"findings"},"decision":"approve","summary":"a useful charter","issues":[]}""";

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
        Mode = StoreMode.Fresh;
    }

    // ── review: a re-entry keeps its context and lineage ─────────────

    [Test]
    public async Task AfterACrash_TheRevision_StillSeesTheTestPlan_AndKeepsItsParent()
    {
        // A charter draft crashed before review. The re-entered run reviews it, the reviewer asks
        // for changes, and the revision must still be written with the accepted test plan in its
        // context and the test plan as its lineage parent.
        Mode = StoreMode.ReEntryAtReview;
        Reviews.Enqueue(RequestChangesReview);
        for (var i = 0; i < 4; i++) Reviews.Enqueue(ApproveReview);
        Llm.Enqueue(Charter);
        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(capture, publisher);

        var runId = await StartAsync(provider, decisionExpiryMinutes: null);

        await ElsaRuntimeHarness.UntilAsync(() => publisher.Last is not null, "the charter acceptance request", TimeSpan.FromSeconds(30));
        await DecideAsync(provider, publisher.Last!.DecisionSessionId, """{"kind":"accept"}""");

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("completed");
        LlmVariables.Should().HaveCount(1, "only the revision calls the model; the crashed draft is reviewed as it is");
        LlmVariables.Single().Should().Contain("Accepted Test Plan",
            "a revision after a crash is written with the same context as the first draft");
        state.Output["parentDocumentId"].Should().Be(TestPlanId.ToString(),
            "a re-entry keeps the test plan as the charter's lineage parent");
        capture.EventTypes().Should().NotContain(ExploratoryCharterEvents.Started, "a re-entry is not a new run");
    }

    // ── review: a failed read is never silent ────────────────────────
    // The charter cites the test plan and takes it as its lineage parent, so a charter written
    // after a failed read would rest on nothing and name the wrong parent. A failed read ends the
    // run failed, with the reason, before any model call.

    [TestCase(StoreMode.TestPlanReadFails, "test plan")]
    [TestCase(StoreMode.CriteriaReadFails, "acceptance criteria")]
    public async Task AFailedRead_EndsFailed_WithTheReason_WithoutWritingACharter(StoreMode mode, string what)
    {
        Mode = mode;
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher());

        var runId = await StartAsync(provider, decisionExpiryMinutes: null);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("failed");
        ((string)state.Output["error"]).Should().Contain($"The accepted {what} could not be read")
            .And.Contain("the document store is unreachable");
        LlmVariables.Should().BeEmpty("no charter is written without the documents it rests on");
        capture.EventTypes().Should().Contain(ExploratoryCharterEvents.Failed)
            .And.NotContain(ExploratoryCharterEvents.Drafted);
    }

    // ── review: a run needs a verified tenant ────────────────────────

    [Test]
    public async Task ARunWithoutAVerifiedTenant_EndsFailed_BeforeAnyRead()
    {
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher());

        var runId = await StartAsync(provider, decisionExpiryMinutes: null, tenant: "");

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("failed");
        ((string)state.Output["error"]).Should().Contain("tenantId is required");
        LlmVariables.Should().BeEmpty();
        capture.EventTypes().Should().Contain(ExploratoryCharterEvents.Failed)
            .And.NotContain(ExploratoryCharterEvents.Started);
    }

    [Test]
    public async Task AnEmptyCharter_IsRepaired_ThenAccepted_UnderItsOwnScopedId()
    {
        Llm.Enqueue(EmptyCharter);
        Llm.Enqueue(Charter);
        for (var i = 0; i < 4; i++) Reviews.Enqueue(ApproveReview);
        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(capture, publisher);

        var runId = await StartAsync(provider, decisionExpiryMinutes: null);

        await ElsaRuntimeHarness.UntilAsync(() => publisher.Last is not null, "the charter acceptance request", TimeSpan.FromSeconds(30));
        await DecideAsync(provider, publisher.Last!.DecisionSessionId, """{"kind":"accept"}""");

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("completed",
            "the accepted research report under the bare issue id must not stand in for the charter");
        state.Output["parentDocumentId"].Should().Be(TestPlanId.ToString());
        using (var charter = JsonDocument.Parse((string)state.Output["charterJson"]))
            charter.RootElement.GetProperty("findings").GetArrayLength().Should().Be(1);

        LlmIssueIds.Should().OnlyContain(id => id == BaseIssueId + "#exploratory-charter");
        LlmVariables.Should().HaveCount(2, "the empty charter failed EMPTY_FINDINGS and was repaired once");
        LlmVariables.First().Should().Contain("Accepted Test Plan").And.Contain("POST /api/reports/{id}/export");
        LlmVariables.Last().Should().Contain("no findings",
            "the repair notes carry the EMPTY_FINDINGS message back to the producer");

        capture.EventTypes().Should()
            .ContainInOrder(ExploratoryCharterEvents.Started, ExploratoryCharterEvents.Drafted, ExploratoryCharterEvents.Accepted)
            .And.NotContain(ExploratoryCharterEvents.Failed);
    }

    [Test]
    public async Task ACharterNobodyDecidesOn_EndsDecisionExpired_Loudly()
    {
        Llm.Enqueue(Charter);
        for (var i = 0; i < 4; i++) Reviews.Enqueue(ApproveReview);
        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(capture, publisher);

        var runId = await StartAsync(provider, decisionExpiryMinutes: 30);

        await ElsaRuntimeHarness.UntilAsync(() => publisher.Last is not null, "the charter acceptance request", TimeSpan.FromSeconds(30));
        await ElsaRuntimeHarness.WaitForDecisionBookmarkAsync(provider, publisher.Last!.DecisionSessionId);
        var decision = (await provider.GetRequiredService<IBookmarkStore>().FindManyAsync(
                new Elsa.Workflows.Runtime.Filters.BookmarkFilter
                {
                    Name = WaitForDocumentDecisionActivity.DecisionBookmarkName(Tenant, publisher.Last.DecisionSessionId),
                }, CancellationToken.None))
            .Single();
        await ElsaRuntimeHarness.FireTimerAsync(provider, decision.WorkflowInstanceId);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().NotBe("completed");
        state.Output["outcome"].Should().Be(DocumentLifecycleOutcome.DecisionExpired.ToWire());
        ((string)state.Output["error"]).Should().NotBeEmpty();
        capture.EventTypes().Should().Contain(ExploratoryCharterEvents.Failed).And.NotContain(ExploratoryCharterEvents.Accepted);
    }

    // ── harness ──────────────────────────────────────────────────────

    private static async Task<string> StartAsync(IServiceProvider provider, int? decisionExpiryMinutes, string tenant = Tenant)
    {
        var input = new Dictionary<string, object>
        {
            ["repository"] = "acme/shop",
            ["issueNumber"] = 7,
            ["tenantId"] = tenant,
            ["workItemJson"] = """{"title":"export reports as CSV"}""",
            ["testTarget"] = "POST /api/reports/{id}/export",
        };
        if (decisionExpiryMinutes is int m) input["decisionExpiryMinutes"] = m;

        var client = await provider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync();
        var run = await client.CreateAndRunInstanceAsync(new Elsa.Workflows.Runtime.Messages.CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = Elsa.Workflows.Models.WorkflowDefinitionHandle.ByDefinitionId(ExploratoryCharterWorkflow.DefinitionId),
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
            provider.GetRequiredService<Elsa.KeyValues.Contracts.IKeyValueStore>(), CancellationToken.None);
    }

    private static async Task<ServiceProvider> BuildHostAsync(CapturingHandler capture, CapturingPublisher publisher)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(publisher);
        services.AddSingleton<IAcceptanceRequestPublisher>(publisher);
        services.AddSingleton<ILifecycleReEntryService, Store>();

        // Elsa's in-memory key-value store needs its backing store registered; production uses the
        // runtime database's KeyValuePairs table. The decision resume endpoint keeps early answers there.
        services.AddSingleton<Elsa.Common.Services.MemoryStore<Elsa.KeyValues.Entities.SerializedKeyValuePair>>();
        services.AddElsa(elsa =>
        {
            elsa.Configure<Elsa.KeyValues.Features.KeyValueFeature>();
            elsa.UseWorkflowRuntime();
            elsa.AddActivitiesFrom<EmitDocumentEventActivity>();
            elsa.AddWorkflow<ExploratoryCharterWorkflow>();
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

    /// <summary>
    /// The issue has an accepted test plan, and an accepted research report under the BARE issue id.
    /// The charter's own findings (scoped id) start fresh.
    /// </summary>
    private sealed class Store : ILifecycleReEntryService
    {
        public Task<LifecycleResumePosition> ReconstructAsync(Guid? tenantId, string issueId, string documentTypeKey, CancellationToken ct)
        {
            if ((Mode == StoreMode.TestPlanReadFails && documentTypeKey == "test-plan")
                || (Mode == StoreMode.CriteriaReadFails && documentTypeKey == "acceptance-criteria"))
                throw new InvalidOperationException("the document store is unreachable");
            if (Mode == StoreMode.ReEntryAtReview && documentTypeKey == "findings" && issueId == BaseIssueId + "#exploratory-charter")
                return Task.FromResult(new LifecycleResumePosition
                {
                    DocumentTypeKey = documentTypeKey,
                    ResumeAt = LifecycleResumeStage.Review,
                    ExistingDocumentId = DraftCharterId,
                    ExistingRevision = 1,
                    Basis = "produced-but-unreviewed at revision 1",
                });
            return Task.FromResult(
                documentTypeKey == "test-plan" && issueId == BaseIssueId ? Complete(documentTypeKey, TestPlanId)
                : documentTypeKey == "findings" && issueId == BaseIssueId ? Complete(documentTypeKey, ResearchId)
                : LifecycleResumePosition.Fresh(documentTypeKey, "fresh"));
        }

        private static LifecycleResumePosition Complete(string type, Guid id) => new()
        {
            DocumentTypeKey = type,
            ResumeAt = LifecycleResumeStage.Complete,
            ExistingDocumentId = id,
            Basis = "accepted " + type,
        };

        public Task<DocumentEnvelope?> GetDocumentBodyAsync(Guid? tenantId, Guid documentId, CancellationToken ct)
        {
            var (type, json) = documentId == TestPlanId ? ("test-plan", AcceptedTestPlan)
                : documentId == ResearchId ? ("findings", ResearchReport)
                : documentId == DraftCharterId ? ("findings", Charter)
                : ("", "");
            return Task.FromResult<DocumentEnvelope?>(type.Length == 0 ? null : new DocumentEnvelope
            {
                Id = documentId,
                Type = type,
                SchemaVersion = 1,
                IssueId = BaseIssueId,
                CorrelationId = BaseIssueId,
                ProducedBy = DocumentProducer.Create("tester", "plan-test-strategy", "test-plan-authoring"),
                State = documentId == DraftCharterId ? DocumentState.Validated : DocumentState.Accepted,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                Payload = JsonDocument.Parse(json).RootElement.Clone(),
            });
        }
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

        public Task PublishAsync(AcceptanceRequest request, CancellationToken ct)
        {
            _requests.Enqueue(request);
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly List<string> _bodies = new();

        public List<string?> EventTypes()
        {
            lock (_bodies) return ElsaRuntimeHarness.EventsIn(_bodies).Select(e => e.GetProperty("eventType").GetString()).ToList();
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
