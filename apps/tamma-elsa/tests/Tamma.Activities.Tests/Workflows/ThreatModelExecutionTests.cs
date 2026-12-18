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
/// Story 41-19 — the REAL <see cref="ThreatModelWorkflow"/> dispatching the REAL
/// <see cref="DocumentLifecycleWorkflow"/>; only the model call, the review and the document
/// store's read are stubbed.
/// <list type="bullet">
///   <item><description>AC1: a fully mitigated model is produced from the accepted plan and design,
///     reviewed, and accepted by the orchestrator.</description></item>
///   <item><description>AC2: a model with high risk left cannot be accepted by the orchestrator; the
///     run ends escalated, loudly. A person may still accept it.</description></item>
///   <item><description>A model the validator rejects is repaired with the notes in its context.</description></item>
///   <item><description>A failed read ends the run failed, before any model call; an absent document
///     is fine.</description></item>
/// </list>
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(ElsaRuntimeHarness.Category)]
public class ThreatModelExecutionTests
{
    private const string Tenant = "41194119-4119-4119-4119-411941194119";
    private const string IssueId = "acme/shop#9";
    private static readonly Guid PlanId = Guid.Parse("0d0d0d0d-4119-4119-4119-000000000001");
    private static readonly Guid DesignId = Guid.Parse("0d0d0d0d-4119-4119-4119-000000000002");

    public enum StoreMode
    {
        /// <summary>An accepted plan and an accepted design; the threat model starts fresh.</summary>
        Fresh,
        /// <summary>Nothing upstream was accepted.</summary>
        NoUpstream,
        /// <summary>The plan read throws (the store is down).</summary>
        PlanReadFails,
        /// <summary>The design read throws.</summary>
        DesignReadFails,
    }

    private static StoreMode Mode = StoreMode.Fresh;

    private const string AcceptedPlan =
        """{"summary":"Queue CSV exports","tasks":[{"id":"T-1","title":"Add an ownership check to the export handler"}]}""";

    private const string AcceptedDesign =
        """{"summary":"Exports run on a background queue","recommendation":"queue"}""";

    private const string Mitigated =
        """{"assets":[{"id":"A1","name":"the account export endpoint"}],"threats":[{"id":"T1","assetRef":"A1","category":"elevation-of-privilege","description":"one user exports another user's data","mitigation":"Task T-1 adds an ownership check in the handler and the job","residualRisk":"low"}]}""";

    private const string OpenHighRisk =
        """{"assets":[{"id":"A1","name":"the account export endpoint"}],"threats":[{"id":"T1","assetRef":"A1","category":"elevation-of-privilege","description":"the export job takes the account id from the request","mitigation":"Task T-1 checks ownership in the handler only","residualRisk":"high"}],"escalation":"T1 goes to the security owner."}""";

    // High risk with no escalation note: the validator rejects it.
    private const string HighRiskNoEscalation =
        """{"assets":[{"id":"A1","name":"the account export endpoint"}],"threats":[{"id":"T1","assetRef":"A1","category":"elevation-of-privilege","description":"d","mitigation":"handler only","residualRisk":"high"}]}""";

    private const string ApproveReview =
        """{"subject":{"kind":"document","documentId":"0192a8b0-1111-7abc-8def-000000000001","documentType":"threat-model"},"decision":"approve","summary":"a sound model","issues":[]}""";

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

    [Test]
    public async Task AFullyMitigatedModel_IsAcceptedByTheOrchestrator_FromThePlanAndTheDesign()
    {
        Llm.Enqueue(Mitigated);
        for (var i = 0; i < 4; i++) Reviews.Enqueue(ApproveReview);
        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(capture, publisher);

        var runId = await StartAsync(provider);
        await ElsaRuntimeHarness.UntilAsync(() => publisher.Last is not null, "the acceptance request", TimeSpan.FromSeconds(30));
        await DecideAsync(provider, publisher.Last!.DecisionSessionId, "orchestrator");

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("completed");
        state.Output["parentDocumentId"].Should().Be(PlanId.ToString(), "the plan is what the model is of");
        state.Output["openHighRiskCount"].Should().Be(0);

        LlmIssueIds.Should().OnlyContain(id => id == IssueId, "threat-model has one producer: no scope on the id");
        LlmVariables.Should().ContainSingle();
        LlmVariables.Single().Should().Contain("Add an ownership check to the export handler")
            .And.Contain("Accepted Design");

        capture.EventTypes().Should()
            .ContainInOrder(ThreatModelEvents.Started, ThreatModelEvents.Drafted, ThreatModelEvents.Accepted)
            .And.NotContain(ThreatModelEvents.Failed);
    }

    [Test]
    public async Task OpenHighRisk_CannotBeAcceptedByTheOrchestrator_TheRunEndsEscalated()
    {
        Llm.Enqueue(OpenHighRisk);
        for (var i = 0; i < 4; i++) Reviews.Enqueue(ApproveReview);
        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(capture, publisher);

        var runId = await StartAsync(provider);
        await ElsaRuntimeHarness.UntilAsync(() => publisher.Last is not null, "the acceptance request", TimeSpan.FromSeconds(30));
        await DecideAsync(provider, publisher.Last!.DecisionSessionId, "orchestrator");

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be(DocumentLifecycleResult.StatusEscalated,
            "only a person may accept a threat model with high risk left");
        ((string)state.Output["error"]).Should().NotBeEmpty();
        capture.EventTypes().Should().Contain(ThreatModelEvents.Failed)
            .And.NotContain(ThreatModelEvents.Accepted)
            .And.NotContain(DocumentEvents.Accepted);
    }

    [Test]
    public async Task OpenHighRisk_APersonMayAccept_AndTheAcceptedEventNamesTheOpenThreat()
    {
        Llm.Enqueue(OpenHighRisk);
        for (var i = 0; i < 4; i++) Reviews.Enqueue(ApproveReview);
        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(capture, publisher);

        var runId = await StartAsync(provider);
        await ElsaRuntimeHarness.UntilAsync(() => publisher.Last is not null, "the acceptance request", TimeSpan.FromSeconds(30));
        await DecideAsync(provider, publisher.Last!.DecisionSessionId, "user", deciderId: "security@acme.test");

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("completed");
        state.Output["openHighRiskCount"].Should().Be(1);
        var accepted = capture.Events().Single(e => e.GetProperty("eventType").GetString() == ThreatModelEvents.Accepted);
        using var payload = JsonDocument.Parse(accepted.GetProperty("data").GetProperty("payload").GetString()!);
        payload.RootElement.GetProperty("openHighRiskThreatIds").EnumerateArray().Select(e => e.GetString())
            .Should().Equal("T1");
    }

    [Test]
    public async Task AModelTheValidatorRejects_IsRepaired_WithTheNotesInItsContext()
    {
        Llm.Enqueue(HighRiskNoEscalation);
        Llm.Enqueue(Mitigated);
        for (var i = 0; i < 4; i++) Reviews.Enqueue(ApproveReview);
        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(capture, publisher);

        var runId = await StartAsync(provider);
        await ElsaRuntimeHarness.UntilAsync(() => publisher.Last is not null, "the acceptance request", TimeSpan.FromSeconds(30));
        await DecideAsync(provider, publisher.Last!.DecisionSessionId, "orchestrator");

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("completed");
        LlmVariables.Should().HaveCount(2, "the first draft failed validation and was repaired once");
        LlmVariables.Last().Should().Contain("Accepted Design",
            "the repair keeps the design in the declared carrier")
            .And.Contain("escalation", "the repair notes name what the validator rejected");
    }

    [Test]
    public async Task WithNothingUpstream_TheModelIsStillWritten()
    {
        Mode = StoreMode.NoUpstream;
        Llm.Enqueue(Mitigated);
        for (var i = 0; i < 4; i++) Reviews.Enqueue(ApproveReview);
        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(capture, publisher);

        var runId = await StartAsync(provider);
        await ElsaRuntimeHarness.UntilAsync(() => publisher.Last is not null, "the acceptance request", TimeSpan.FromSeconds(30));
        await DecideAsync(provider, publisher.Last!.DecisionSessionId, "orchestrator");

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("completed", "an absent plan or design is not a failure");
        state.Output["parentDocumentId"].Should().Be("");
        LlmVariables.Single().Should().NotContain("Accepted Design");
    }

    [TestCase(StoreMode.PlanReadFails, "plan")]
    [TestCase(StoreMode.DesignReadFails, "design")]
    public async Task AFailedRead_EndsFailed_WithTheReason_WithoutWritingAModel(StoreMode mode, string what)
    {
        Mode = mode;
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher());

        var runId = await StartAsync(provider);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("failed");
        ((string)state.Output["error"]).Should().Contain($"The accepted {what} could not be read")
            .And.Contain("the document store is unreachable");
        LlmVariables.Should().BeEmpty("no model is written without the documents it rests on");
        capture.EventTypes().Should().Contain(ThreatModelEvents.Failed)
            .And.NotContain(ThreatModelEvents.Drafted);
    }

    [Test]
    public async Task ARunWithoutAVerifiedTenant_EndsFailed_BeforeAnyRead()
    {
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher());

        var runId = await StartAsync(provider, tenant: "");

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("failed");
        ((string)state.Output["error"]).Should().Contain("tenantId is required");
        LlmVariables.Should().BeEmpty();
        capture.EventTypes().Should().Contain(ThreatModelEvents.Failed)
            .And.NotContain(ThreatModelEvents.Started);
    }

    // ── harness ──────────────────────────────────────────────────────

    private static async Task<string> StartAsync(IServiceProvider provider, string tenant = Tenant)
    {
        var input = new Dictionary<string, object>
        {
            ["repository"] = "acme/shop",
            ["issueNumber"] = 9,
            ["tenantId"] = tenant,
            ["workItemJson"] = """{"title":"export reports as CSV"}""",
        };

        var client = await provider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync();
        var run = await client.CreateAndRunInstanceAsync(new Elsa.Workflows.Runtime.Messages.CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = Elsa.Workflows.Models.WorkflowDefinitionHandle.ByDefinitionId(ThreatModelWorkflow.DefinitionId),
            Input = input,
        });
        return run.WorkflowInstanceId;
    }

    private static async Task DecideAsync(IServiceProvider provider, Guid session, string channel, string? deciderId = null)
    {
        await ElsaRuntimeHarness.WaitForDecisionBookmarkAsync(provider, session);
        await DocumentDecisionResumeEndpoint.Resume(
            new DocumentDecisionResumeEndpoint.ResumeRequest(
                SessionId: session,
                TenantId: Tenant,
                DecisionJson: """{"kind":"accept"}""",
                Feedback: null,
                DeciderId: deciderId,
                DeciderDisplay: null,
                Channel: channel,
                RulesReference: "system-default@1"),
            provider.GetRequiredService<IBookmarkStore>(),
            provider.GetRequiredService<IWorkflowRuntime>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>(),
            provider.GetRequiredService<Elsa.KeyValues.Contracts.IKeyValueStore>(),
            CancellationToken.None);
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
            elsa.AddWorkflow<ThreatModelWorkflow>();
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

    /// <summary>The issue has an accepted plan and design (per <see cref="Mode"/>); the threat model starts fresh.</summary>
    private sealed class Store : ILifecycleReEntryService
    {
        public Task<LifecycleResumePosition> ReconstructAsync(Guid? tenantId, string issueId, string documentTypeKey, CancellationToken ct)
        {
            if ((Mode == StoreMode.PlanReadFails && documentTypeKey == "plan")
                || (Mode == StoreMode.DesignReadFails && documentTypeKey == "design"))
                throw new InvalidOperationException("the document store is unreachable");
            var upstream = Mode != StoreMode.NoUpstream && issueId == IssueId;
            return Task.FromResult(
                upstream && documentTypeKey == "plan" ? Complete(documentTypeKey, PlanId)
                : upstream && documentTypeKey == "design" ? Complete(documentTypeKey, DesignId)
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
            var (type, json) = documentId == PlanId ? ("plan", AcceptedPlan)
                : documentId == DesignId ? ("design", AcceptedDesign)
                : ("", "");
            return Task.FromResult<DocumentEnvelope?>(type.Length == 0 ? null : new DocumentEnvelope
            {
                Id = documentId,
                Type = type,
                SchemaVersion = 1,
                IssueId = IssueId,
                CorrelationId = IssueId,
                ProducedBy = DocumentProducer.Create("architect", "plan-system-design", "plan-generation"),
                State = DocumentState.Accepted,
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

        public List<JsonElement> Events()
        {
            lock (_bodies) return ElsaRuntimeHarness.EventsIn(_bodies);
        }

        public List<string?> EventTypes() => Events().Select(e => e.GetProperty("eventType").GetString()).ToList();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (TenantRulesRoute.SystemDefault(request) is { } tenantRules) return tenantRules;
            var body = request.Content is not null ? await request.Content.ReadAsStringAsync(ct) : "";
            if (body.Length > 0) lock (_bodies) _bodies.Add(body);
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("{\"ok\":true,\"persisted\":1}", Encoding.UTF8, "application/json"),
            };
        }
    }
}
