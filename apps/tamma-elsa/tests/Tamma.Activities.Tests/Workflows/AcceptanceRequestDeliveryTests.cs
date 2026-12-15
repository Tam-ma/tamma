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
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// The accept gate's request must reach the Orchestrator for the run's tenant. The REAL
/// <see cref="DocumentLifecycleWorkflow"/> publishes through the REAL <see cref="EngineChannelPublisher"/>;
/// only the model, the review and the HTTP transport are stubbed.
///
/// <para>Before this fix the publisher built the envelope with an empty tenant and sent no
/// <c>X-Tenant-Id</c>, so <c>POST /api/engine/channel/outbox</c> answered 400 ("no tenant could be
/// resolved") and the publisher logged and swallowed it: no acceptance request from any
/// document-lifecycle workflow reached the Orchestrator — and the run waited for a decision nobody
/// had been asked for. Now an undelivered request ends the wait at once: the lifecycle escalates as
/// <c>request-undelivered</c> with an <c>APPROVAL.REQUEST.FAILED</c> event.</para>
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(ElsaRuntimeHarness.Category)]
public class AcceptanceRequestDeliveryTests
{
    private const string Tenant = "7e7e7e7e-0000-4000-8000-000000000001";

    private const string Decomposition =
        "{\"summary\":\"Split rate limiting.\",\"subtasks\":[" +
        "{\"id\":\"ST-1\",\"title\":\"Middleware\",\"description\":\"limiter\",\"estimateHours\":6,\"complexity\":\"medium\",\"dependsOn\":[]}]}";

    private const string Approve =
        """{"subject":{"kind":"document","documentId":"0192a8b0-1111-7abc-8def-000000000001","documentType":"decomposition"},"decision":"approve","summary":"good","issues":[]}""";

    [Test]
    public async Task TheAcceptanceRequest_IsPostedForTheRunsTenant()
    {
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture);

        await StartAsync(provider, Tenant);

        await ElsaRuntimeHarness.UntilAsync(() => capture.Outbox.Any(), "the outbox post", TimeSpan.FromSeconds(30));

        var (header, body) = capture.Outbox.Single();
        header.Should().Be(Tenant, "the API resolves the outbox write's tenant from X-Tenant-Id or the envelope");
        using var outer = JsonDocument.Parse(body);
        using var envelope = JsonDocument.Parse(outer.RootElement.GetProperty("envelopeJson").GetString()!);
        envelope.RootElement.GetProperty("tenantId").GetString().Should().Be(Tenant);
        envelope.RootElement.GetProperty("audience").GetString().Should().Be("orchestrator");
    }

    [Test]
    public async Task ARefusedOutboxWrite_EscalatesAsRequestUndelivered_WithAnEvent()
    {
        var capture = new CapturingHandler { OutboxStatus = HttpStatusCode.BadRequest };
        await using var provider = await BuildHostAsync(capture);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(
            provider, await StartAsync(provider, Tenant), TimeSpan.FromSeconds(30));

        state.Output["status"].Should().Be("escalated", "nobody can answer a request they never received");
        state.Output["outcome"].Should().Be("request-undelivered");
        capture.EventTypes().Should().Contain(ApprovalEvents.RequestFailed)
            .And.NotContain(ApprovalEvents.Requested, "the wait never started");
        var failed = capture.Event(ApprovalEvents.RequestFailed);
        failed.GetProperty("status").GetString().Should().Be("error");
        failed.GetProperty("data").GetProperty("detail").GetString().Should().Contain("refused");
    }

    [Test]
    public async Task ARunWithoutATenant_EscalatesAsRequestUndelivered_WithoutPosting()
    {
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(
            provider, await StartAsync(provider, ""), TimeSpan.FromSeconds(30));

        state.Output["status"].Should().Be("escalated");
        state.Output["outcome"].Should().Be("request-undelivered");
        capture.Outbox.Should().BeEmpty("the API refuses a write it cannot scope to a tenant");
        capture.Event(ApprovalEvents.RequestFailed).GetProperty("data").GetProperty("detail").GetString()
            .Should().Contain("no tenant");
    }

    private static async Task<string> StartAsync(IServiceProvider provider, string tenantId)
    {
        var client = await provider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync();
        await client.CreateAndRunInstanceAsync(new Elsa.Workflows.Runtime.Messages.CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = Elsa.Workflows.Models.WorkflowDefinitionHandle.ByDefinitionId("document-lifecycle"),
            Input = new Dictionary<string, object>
            {
                ["producerRole"] = "senior_developer",
                ["producerAction"] = "decompose-issue",
                ["producerVariablesJson"] = "{\"workItemJson\":\"x\"}",
                ["documentType"] = "decomposition",
                ["issueId"] = "acme/shop#7",
                ["correlationId"] = "acme/shop#7",
                ["acceptanceRulesJson"] = "",
                ["tenantId"] = tenantId,
            },
        });
        return client.WorkflowInstanceId;
    }

    private static async Task<ServiceProvider> BuildHostAsync(CapturingHandler capture)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        // The production publisher, exactly as the engine host registers it.
        services.AddSingleton<EngineChannelPublisher>();
        services.AddSingleton<IAcceptanceRequestPublisher>(sp => sp.GetRequiredService<EngineChannelPublisher>());
        services.AddSingleton<ILifecycleReEntryService, NullLifecycleReEntryService>();

        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowRuntime();
            elsa.AddActivitiesFrom<EmitDocumentEventActivity>();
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
        services.AddTransient(_ => new Tamma.Activities.LlmCall.TammaApiClient(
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
                    new SetOutput { Id = "OutResponse", OutputName = new("llmResponse"), OutputValue = new(_ => (object)Decomposition) },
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
                    new SetOutput { Id = "OutReview", OutputName = new("reviewJson"), OutputValue = new(_ => (object)Approve) },
                },
            };
        }
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly List<string> _bodies = new();

        public ConcurrentQueue<(string? TenantHeader, string Body)> Outbox { get; } = new();

        /// <summary>What the outbox endpoint answers.</summary>
        public HttpStatusCode OutboxStatus { get; init; } = HttpStatusCode.OK;

        private List<JsonElement> Events()
        {
            lock (_bodies) return ElsaRuntimeHarness.EventsIn(_bodies).ToList();
        }

        public List<string?> EventTypes() => Events().Select(e => e.GetProperty("eventType").GetString()).ToList();

        public JsonElement Event(string type) => Events().Single(e => e.GetProperty("eventType").GetString() == type);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (TenantRulesRoute.SystemDefault(request) is { } tenantRules) return tenantRules;
            var body = request.Content is not null ? await request.Content.ReadAsStringAsync(ct) : "";
            if (request.RequestUri?.AbsolutePath == "/api/engine/channel/outbox")
            {
                var header = request.Headers.TryGetValues("X-Tenant-Id", out var values) ? values.FirstOrDefault() : null;
                Outbox.Enqueue((header, body));
                if (OutboxStatus != HttpStatusCode.OK)
                    return new HttpResponseMessage(OutboxStatus)
                    {
                        Content = new StringContent("{\"error\":\"no tenant could be resolved\"}", Encoding.UTF8, "application/json"),
                    };
            }
            else if (body.Length > 0)
            {
                lock (_bodies) _bodies.Add(body);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"persisted\":1}", Encoding.UTF8, "application/json"),
            };
        }
    }
}
