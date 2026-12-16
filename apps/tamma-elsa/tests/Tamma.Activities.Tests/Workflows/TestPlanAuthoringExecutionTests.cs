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
/// Story 41-13 — the REAL <see cref="TestPlanAuthoringWorkflow"/> dispatching the REAL
/// <see cref="DocumentLifecycleWorkflow"/>; only the model call, the review and the document
/// store's read are stubbed.
/// <list type="bullet">
///   <item><description>AC1 + AC2: with accepted acceptance criteria, a plan that leaves a criterion
///     untested fails validation, the lifecycle repairs it, and the repaired plan is accepted. The
///     criteria document is the parent.</description></item>
///   <item><description>Bounded wait: a plan nobody decides on ends <c>decision-expired</c> with a
///     loud <c>TEST_PLAN.AUTHORING.FAILED</c>, never parked forever.</description></item>
/// </list>
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(ElsaRuntimeHarness.Category)]
public class TestPlanAuthoringExecutionTests
{
    private const string Tenant = "41134113-4113-4113-4113-411341134113";
    private static readonly Guid CriteriaId = Guid.Parse("0c0c0c0c-4113-4113-4113-000000000001");
    private static readonly Guid DraftPlanId = Guid.Parse("0c0c0c0c-4113-4113-4113-000000000002");

    /// <summary>What the stubbed document store holds for the issue.</summary>
    private enum StoreMode
    {
        /// <summary>Accepted acceptance criteria; nothing else.</summary>
        AcceptedCriteria,
        /// <summary>No accepted acceptance criteria.</summary>
        NoCriteria,
        /// <summary>Reading the acceptance criteria fails.</summary>
        CriteriaReadFails,
        /// <summary>Accepted acceptance criteria whose body has no readable criteria list.</summary>
        CriteriaUnusable,
        /// <summary>Accepted criteria, and a test-plan draft that crashed before review: re-entry at Review.</summary>
        ReEntryAtReview,
    }

    private static StoreMode Mode = StoreMode.AcceptedCriteria;

    private const string RequestChangesReview =
        """{"subject":{"kind":"document","documentId":"0192a8b0-1111-7abc-8def-000000000001","documentType":"test-plan"},"decision":"request-changes","summary":"please revise","issues":[{"severity":"major","category":"clarity","description":"say more about encoding","suggestedFix":"split the line"}]}""";

    private const string AcceptedCriteria =
        """{"issueId":"acme/shop#7","criteria":[{"id":"AC-1","form":"checklist","statement":"exports CSV","verifiable":true},{"id":"AC-2","form":"checklist","statement":"UTF-8 encoded","verifiable":true}]}""";

    // Cites AC-1 only, so AC-2 is untested: ACCEPTANCE_CRITERION_NOT_COVERED.
    private const string PlanMissingAc2 =
        """{"scope":"CSV export","riskAreas":[{"name":"encoding","rank":1,"rationale":"non-ASCII names"}],"strategyLines":[{"description":"export round-trip","coverageTarget":"all columns","riskAreaRef":"encoding","acceptanceCriteriaRefs":["AC-1"]}],"environments":["ci"],"entryCriteria":["export merged"],"exitCriteria":["all lines green"]}""";

    private const string PlanCoveringBoth =
        """{"scope":"CSV export","riskAreas":[{"name":"encoding","rank":1,"rationale":"non-ASCII names"}],"strategyLines":[{"description":"export round-trip","coverageTarget":"all columns","riskAreaRef":"encoding","acceptanceCriteriaRefs":["AC-1"]},{"description":"non-ASCII names","coverageTarget":"UTF-8 paths","riskAreaRef":"encoding","acceptanceCriteriaRefs":["AC-2"]}],"environments":["ci"],"entryCriteria":["export merged"],"exitCriteria":["all lines green"]}""";

    private const string ApproveReview =
        """{"subject":{"kind":"document","documentId":"0192a8b0-1111-7abc-8def-000000000001","documentType":"test-plan"},"decision":"approve","summary":"covers the criteria","issues":[]}""";

    private static readonly ConcurrentQueue<string> Llm = new();
    private static readonly ConcurrentQueue<string> LlmVariables = new();
    private static readonly ConcurrentQueue<string> Reviews = new();

    [SetUp]
    public void SetUp()
    {
        Llm.Clear();
        LlmVariables.Clear();
        Reviews.Clear();
        Mode = StoreMode.AcceptedCriteria;
    }

    // ── review F1: re-entry must still check coverage ────────────────

    [Test]
    public async Task AfterACrash_ARevisionThatDropsACriterion_IsRejectedAndRepaired()
    {
        // A draft covering both criteria crashed before review. The re-entered run reviews it, the
        // reviewer asks for changes, and the revision drops AC-2. The coverage rule must still fire,
        // so the revision is repaired before it can be accepted.
        Mode = StoreMode.ReEntryAtReview;
        Reviews.Enqueue(RequestChangesReview);
        for (var i = 0; i < 4; i++) Reviews.Enqueue(ApproveReview);
        Llm.Enqueue(PlanMissingAc2);
        Llm.Enqueue(PlanCoveringBoth);
        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(capture, publisher);

        var runId = await StartAsync(provider, decisionExpiryMinutes: null);

        await ElsaRuntimeHarness.UntilAsync(() => publisher.Last is not null, "the test-plan acceptance request", TimeSpan.FromSeconds(30));
        await DecideAsync(provider, publisher.Last!.DecisionSessionId, """{"kind":"accept"}""");

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("completed");
        LlmVariables.Should().HaveCount(2, "the revision that dropped AC-2 failed the coverage rule and was repaired");
        LlmVariables.Last().Should().Contain("is cited by no strategy line");
        using var plan = JsonDocument.Parse((string)state.Output["testPlanJson"]);
        plan.RootElement.GetProperty("strategyLines").GetArrayLength().Should().Be(2,
            "a plan that drops a criterion is never the accepted one");
        capture.EventTypes().Should().NotContain(TestPlanEvents.Started, "a re-entry is not a new run");
    }

    // ── review F2/F3: a coverage check that cannot run is never silent ──

    [Test]
    public async Task ACriteriaReadFailure_EndsFailed_WithoutProducingAPlan()
    {
        Mode = StoreMode.CriteriaReadFails;
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher());

        var runId = await StartAsync(provider, decisionExpiryMinutes: null);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("failed");
        ((string)state.Output["error"]).Should().Contain("acceptance criteria could not be read");
        LlmVariables.Should().BeEmpty("a plan is never produced without its coverage check");
        capture.EventTypes().Should().Contain(TestPlanEvents.CoverageCheckSkipped)
            .And.Contain(TestPlanEvents.Failed)
            .And.NotContain(TestPlanEvents.Accepted);
    }

    [Test]
    public async Task AcceptedCriteriaThatCannotBeParsed_EndFailed_WithoutProducingAPlan()
    {
        Mode = StoreMode.CriteriaUnusable;
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher());

        var runId = await StartAsync(provider, decisionExpiryMinutes: null);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("failed");
        ((string)state.Output["error"]).Should().Contain("no readable criteria");
        LlmVariables.Should().BeEmpty();
        capture.EventTypes().Should().Contain(TestPlanEvents.CoverageCheckSkipped).And.Contain(TestPlanEvents.Failed);
    }

    [Test]
    public async Task WithNoAcceptedCriteria_ThePlanIsWritten_AndTheSkippedCheckIsRecorded()
    {
        Mode = StoreMode.NoCriteria;
        Llm.Enqueue(PlanCoveringBoth);
        for (var i = 0; i < 4; i++) Reviews.Enqueue(ApproveReview);
        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(capture, publisher);

        var runId = await StartAsync(provider, decisionExpiryMinutes: null);
        await ElsaRuntimeHarness.UntilAsync(() => publisher.Last is not null, "the test-plan acceptance request", TimeSpan.FromSeconds(30));
        await DecideAsync(provider, publisher.Last!.DecisionSessionId, """{"kind":"accept"}""");

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("completed");
        capture.EventTypes().Should().Contain(TestPlanEvents.CoverageCheckSkipped)
            .And.Contain(TestPlanEvents.Accepted);
    }

    // ── review F5: a run needs a verified tenant ─────────────────────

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
        capture.EventTypes().Should().Contain(TestPlanEvents.Failed);
    }

    [Test]
    public async Task APlanThatLeavesACriterionUntested_IsRepaired_ThenAccepted()
    {
        Llm.Enqueue(PlanMissingAc2);
        Llm.Enqueue(PlanCoveringBoth);
        for (var i = 0; i < 4; i++) Reviews.Enqueue(ApproveReview);
        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(capture, publisher);

        var runId = await StartAsync(provider, decisionExpiryMinutes: null);

        await ElsaRuntimeHarness.UntilAsync(() => publisher.Last is not null, "the test-plan acceptance request", TimeSpan.FromSeconds(30));
        await DecideAsync(provider, publisher.Last!.DecisionSessionId, """{"kind":"accept"}""");

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("completed");
        state.Output["parentDocumentId"].Should().Be(CriteriaId.ToString(),
            "the accepted acceptance criteria are the plan's parent");
        using (var plan = JsonDocument.Parse((string)state.Output["testPlanJson"]))
            plan.RootElement.GetProperty("strategyLines").GetArrayLength().Should().Be(2,
                "the accepted plan is the repaired one, which tests both criteria");

        LlmVariables.Should().HaveCount(2, "the first draft failed the trace rule and was repaired once");
        LlmVariables.First().Should().Contain("AC-1").And.Contain("AC-2",
            "the producer sees the accepted criteria in its declared contextFindings carrier");
        LlmVariables.Last().Should().Contain("is cited by no strategy line",
            "the repair notes carry the trace rule's message (ACCEPTANCE_CRITERION_NOT_COVERED) back to the producer");

        capture.EventTypes().Should()
            .ContainInOrder(TestPlanEvents.Started, TestPlanEvents.Drafted, TestPlanEvents.Accepted)
            .And.NotContain(TestPlanEvents.Failed);
    }

    [Test]
    public async Task APlanNobodyDecidesOn_EndsDecisionExpired_Loudly()
    {
        Llm.Enqueue(PlanCoveringBoth);
        for (var i = 0; i < 4; i++) Reviews.Enqueue(ApproveReview);
        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(capture, publisher);

        var runId = await StartAsync(provider, decisionExpiryMinutes: 30);

        await ElsaRuntimeHarness.UntilAsync(() => publisher.Last is not null, "the test-plan acceptance request", TimeSpan.FromSeconds(30));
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
        capture.EventTypes().Should().Contain(TestPlanEvents.Failed).And.NotContain(TestPlanEvents.Accepted);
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
        };
        if (decisionExpiryMinutes is int m) input["decisionExpiryMinutes"] = m;

        var client = await provider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync();
        var run = await client.CreateAndRunInstanceAsync(new Elsa.Workflows.Runtime.Messages.CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = Elsa.Workflows.Models.WorkflowDefinitionHandle.ByDefinitionId(TestPlanAuthoringWorkflow.DefinitionId),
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
        services.AddSingleton<ILifecycleReEntryService, AcceptedCriteriaStore>();

        // Elsa's in-memory key-value store needs its backing store registered; production uses the
        // runtime database's KeyValuePairs table. The decision resume endpoint keeps early answers there.
        services.AddSingleton<Elsa.Common.Services.MemoryStore<Elsa.KeyValues.Entities.SerializedKeyValuePair>>();
        services.AddElsa(elsa =>
        {
            elsa.Configure<Elsa.KeyValues.Features.KeyValueFeature>();
            elsa.UseWorkflowRuntime();
            elsa.AddActivitiesFrom<EmitDocumentEventActivity>();
            elsa.AddWorkflow<TestPlanAuthoringWorkflow>();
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

    /// <summary>The issue has accepted acceptance criteria and nothing else.</summary>
    private sealed class AcceptedCriteriaStore : ILifecycleReEntryService
    {
        public Task<LifecycleResumePosition> ReconstructAsync(Guid? tenantId, string issueId, string documentTypeKey, CancellationToken ct)
        {
            if (documentTypeKey == "acceptance-criteria")
            {
                if (Mode == StoreMode.CriteriaReadFails)
                    throw new InvalidOperationException("the document store is unreachable");
                if (Mode == StoreMode.NoCriteria)
                    return Task.FromResult(LifecycleResumePosition.Fresh(documentTypeKey, "fresh"));
                return Task.FromResult(Complete(documentTypeKey, CriteriaId));
            }
            if (documentTypeKey == "test-plan" && Mode == StoreMode.ReEntryAtReview)
                return Task.FromResult(new LifecycleResumePosition
                {
                    DocumentTypeKey = documentTypeKey,
                    ResumeAt = LifecycleResumeStage.Review,
                    ExistingDocumentId = DraftPlanId,
                    ExistingRevision = 1,
                    Basis = "produced-but-unreviewed at revision 1",
                });
            return Task.FromResult(LifecycleResumePosition.Fresh(documentTypeKey, "fresh"));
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
            if (documentId == CriteriaId)
                return Task.FromResult<DocumentEnvelope?>(Envelope(documentId, "acceptance-criteria", DocumentState.Accepted,
                    Mode == StoreMode.CriteriaUnusable ? """{"issueId":"acme/shop#7","criteria":"not a list"}""" : AcceptedCriteria));
            if (documentId == DraftPlanId)
                return Task.FromResult<DocumentEnvelope?>(Envelope(documentId, "test-plan", DocumentState.Validated, PlanCoveringBoth));
            return Task.FromResult<DocumentEnvelope?>(null);
        }

        private static DocumentEnvelope Envelope(Guid id, string type, DocumentState state, string json) => new()
        {
            Id = id,
            Type = type,
            SchemaVersion = 1,
            IssueId = "acme/shop#7",
            CorrelationId = "acme/shop#7",
            ProducedBy = DocumentProducer.Create("product_owner", "define-acceptance-criteria", "acceptance-criteria-authoring"),
            State = state,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Payload = JsonDocument.Parse(json).RootElement.Clone(),
        };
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
