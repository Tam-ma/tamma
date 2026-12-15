using System.Collections.Concurrent;
using System.Net;
using System.Text;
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
using Tamma.Activities.ADL;
using Tamma.Activities.Core;
using Tamma.Activities.Documents;
using Tamma.Activities.Incidents;
using Tamma.Core.Deploy;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 41-22 (review F1) — the decision window survives the whole chain: the REAL
/// <see cref="IncidentResponseWorkflow"/> dispatches the REAL <see cref="IncidentDiagnosisWorkflow"/>,
/// which dispatches the REAL <see cref="DocumentLifecycleWorkflow"/>; only the model call and the
/// review are stubbed. Each hop hands its input over the way the runtime does, so a window that
/// arrives in a form the lifecycle cannot read would leave the wait unbounded, and this test
/// would time out instead of ending <c>decision-expired</c>.
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(ElsaRuntimeHarness.Category)]
public class IncidentDecisionExpiryChainTests
{
    private const string Tenant = "41224122-4122-4122-4122-412241224122";

    private const string Diagnosis =
        """{"analysisSummary":"Checkout returns 500 after the v1.4.2 deploy","hypotheses":[{"rank":1,"description":"The new payment client times out","confidence":0.8,"suggestedFix":"Roll back the payment client","affectedFiles":["src/Payments/Client.cs"]}]}""";

    private const string ApproveReview =
        """{"subject":{"kind":"document","documentId":"0192a8b0-1111-7abc-8def-000000000001","documentType":"diagnosis"},"decision":"approve","summary":"looks right","issues":[]}""";

    private static readonly ConcurrentQueue<string> Llm = new();
    private static readonly ConcurrentQueue<string> Reviews = new();

    [SetUp]
    public void SetUp()
    {
        Llm.Clear();
        Reviews.Clear();
    }

    [TestCase(null, Description = "the incident's default window")]
    [TestCase(60, Description = "a caller's window")]
    public async Task AnUnansweredDiagnosis_EndsDecisionExpired_ThroughEveryHop(int? minutes)
    {
        Llm.Enqueue(Diagnosis);
        Reviews.Enqueue(ApproveReview);
        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(capture, publisher);

        var input = new Dictionary<string, object>
        {
            ["repository"] = "acme/shop",
            ["issueNumber"] = 7,
            ["tenantId"] = Tenant,
            ["workItemJson"] = """{"title":"checkout returns 500"}""",
        };
        if (minutes is int m) input["decisionExpiryMinutes"] = m;

        var runtime = provider.GetRequiredService<IWorkflowRuntime>();
        var client = await runtime.CreateClientAsync();
        var run = await client.CreateAndRunInstanceAsync(new Elsa.Workflows.Runtime.Messages.CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = Elsa.Workflows.Models.WorkflowDefinitionHandle.ByDefinitionId(IncidentResponseWorkflow.DefinitionId),
            Input = input,
        });

        // The lifecycle is two dispatches down; find its decision wait and its timer.
        await ElsaRuntimeHarness.UntilAsync(() => publisher.Last is not null, "the diagnosis acceptance request", TimeSpan.FromSeconds(30));
        await ElsaRuntimeHarness.WaitForDecisionBookmarkAsync(provider, publisher.Last!.DecisionSessionId);
        var decision = (await provider.GetRequiredService<IBookmarkStore>().FindManyAsync(
                new Elsa.Workflows.Runtime.Filters.BookmarkFilter
                {
                    Name = WaitForDocumentDecisionActivity.DecisionBookmarkName(Tenant, publisher.Last.DecisionSessionId),
                }, CancellationToken.None))
            .Single();
        await ElsaRuntimeHarness.FireTimerAsync(provider, decision.WorkflowInstanceId);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, run.WorkflowInstanceId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be(IncidentResponseWorkflow.StatusFailed);
        state.Output["failedStage"].Should().Be("diagnosis");
        state.Output["failedOutcome"].Should().Be(DocumentLifecycleOutcome.DecisionExpired.ToWire(),
            "the first timer of the wait is the end of the window, not a reminder");
        capture.EventTypes().Should().Contain(ApprovalEvents.DecisionExpired)
            .And.NotContain(ApprovalEvents.ReminderSent)
            .And.Contain(IncidentEvents.ResponseFailed);
    }

    private static async Task<ServiceProvider> BuildHostAsync(CapturingHandler capture, CapturingPublisher publisher)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(publisher);
        services.AddSingleton<IAcceptanceRequestPublisher>(publisher);
        services.AddSingleton<ILifecycleReEntryService, NullLifecycleReEntryService>();
        services.AddSingleton<IDeployHistoryReader, EmptyHistory>();

        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowRuntime();
            elsa.AddActivitiesFrom<EmitDocumentEventActivity>();
            elsa.AddWorkflow<IncidentResponseWorkflow>();
            elsa.AddWorkflow<IncidentDiagnosisWorkflow>();
            elsa.AddWorkflow<IncidentResponsePlanWorkflow>();
            elsa.AddWorkflow<IncidentPostmortemWorkflow>();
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

    public class StubLlmCallWorkflow : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = "llm-call";
            builder.Root = new Sequence
            {
                Activities =
                {
                    new SetOutput { Id = "OutSuccess", OutputName = new("success"), OutputValue = new(_ => (object)true) },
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

    private sealed class EmptyHistory : IDeployHistoryReader
    {
        public Task<DeployHistory> ReadAsync(Guid? tenantId, string repository, CancellationToken ct)
            => Task.FromResult(new DeployHistory(Array.Empty<DeployHistoryEvent>()));

        public Task<DeployHistory> ReadRollbackEventsAsync(Guid? tenantId, string repository, CancellationToken ct)
            => Task.FromResult(new DeployHistory(Array.Empty<DeployHistoryEvent>()));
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
