using System.Net;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Activities;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.Core;
using Tamma.Activities.LlmCall;
using Tamma.Activities.Tests.Workflows;

namespace Tamma.Activities.Tests.Core;

/// <summary>
/// Run timing on the real Elsa runtime: a waiting <c>DispatchWorkflow</c> is a stage, its
/// sub-workflow knows that stage, a fire-and-forget dispatch is not a stage and leaves its
/// sub-workflow with the outer stage, the tenant comes from the <c>TenantId</c> variable, and
/// the dispatcher is decorated the way Tamma.ElsaServer's Program.cs decorates it.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
[NonParallelizable]
public class StageTimingRuntimeTests
{
    private const string Tenant = "7d1e5c2a-0b4f-4a8e-9c3d-2f6a1b0e9d47";

    [SetUp]
    public void SetUp()
    {
        lock (Recorder.Seen) Recorder.Seen.Clear();
    }

    [Test]
    public async Task AWaitingDispatch_IsAStage_AndAFireAndForgetOneIsNot()
    {
        using var capture = new CapturingHandler();
        await using var sp = BuildProvider(capture);

        await ElsaRuntimeHarness.RunUntilDoneAsync(sp, StageParent.Id, new Dictionary<string, object>());
        await ElsaRuntimeHarness.UntilAsync(() => { lock (Recorder.Seen) return Recorder.Seen.Count == 2; },
            "both sub-workflows ran");

        Dictionary<string, string?> seen;
        lock (Recorder.Seen) seen = Recorder.Seen.ToDictionary(s => s.Label, s => s.Stage);
        seen["waited"].Should().Be("GeneratePlan", "a waited sub-workflow runs inside its dispatch's stage");
        seen["fired"].Should().BeNull("a fire-and-forget dispatch is not a stage, so its sub-workflow keeps the outer stage (none)");

        var events = capture.Events();
        var started = events.Where(e => e.Type == StageTimingEvents.Started).ToList();
        var ended = events.Where(e => e.Type == StageTimingEvents.Ended).ToList();
        started.Should().ContainSingle().Which.Body.GetProperty("tags").GetProperty("stageId").GetString().Should().Be("GeneratePlan");
        ended.Should().ContainSingle();

        var start = started[0];
        start.Body.GetProperty("data").GetProperty("kind").GetString().Should().Be("sub_workflow");
        start.Body.GetProperty("data").GetProperty("childWorkflow").GetString().Should().Be(WaitedChild.Id);
        start.Tenant.Should().Be(Tenant, "the tenant comes from the TenantId workflow variable");
        ended[0].Body.GetProperty("data").GetProperty("outcome").GetString().Should().Be("completed");
        ended[0].Tenant.Should().Be(Tenant);
    }

    // ── harness ──────────────────────────────────────────────────────────

    private static ServiceProvider BuildProvider(CapturingHandler capture)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElsa(elsa =>
        {
            elsa.AddActivity<Recorder>();
            elsa.AddWorkflow<StageParent>();
            elsa.AddWorkflow<WaitedChild>();
            elsa.AddWorkflow<FiredChild>();
            elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });
        DecorateDispatcher(services);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:ApiUrl"] = "http://tamma.test" })
            .Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton(_ => new TammaApiClient(new HttpClient(capture), NullLogger<TammaApiClient>.Instance, config));
        return ElsaRuntimeHarness.Start(services.BuildServiceProvider());
    }

    /// <summary>The same decoration Tamma.ElsaServer's Program.cs applies after AddElsa.</summary>
    private static void DecorateDispatcher(IServiceCollection services)
    {
        var inner = services.Last(d => d.ServiceType == typeof(IWorkflowDispatcher));
        services.Remove(inner);
        services.Add(new ServiceDescriptor(typeof(IWorkflowDispatcher), sp =>
        {
            IWorkflowDispatcher wrapped = inner switch
            {
                { ImplementationInstance: IWorkflowDispatcher i } => i,
                { ImplementationFactory: { } f } => (IWorkflowDispatcher)f(sp),
                { ImplementationType: { } t } => (IWorkflowDispatcher)ActivatorUtilities.CreateInstance(sp, t),
                _ => throw new InvalidOperationException("IWorkflowDispatcher has no implementation"),
            };
            return new CorrelationPropagatingWorkflowDispatcher(wrapped);
        }, inner.Lifetime));
    }

    public class StageParent : WorkflowBase
    {
        public const string Id = "stage-timing-parent";

        protected override void Build(IWorkflowBuilder builder)
        {
            builder.WithDefinitionId(Id);
            var tenant = builder.WithVariable<string>("TenantId", Tenant);
            builder.Root = new Sequence
            {
                Variables = { tenant },
                Activities =
                {
                    new DispatchWorkflow { Id = "GeneratePlan", WorkflowDefinitionId = new(WaitedChild.Id), WaitForCompletion = new(true) },
                    new DispatchWorkflow { Id = "Notify", WorkflowDefinitionId = new(FiredChild.Id), WaitForCompletion = new(false) },
                },
            };
        }
    }

    public class WaitedChild : WorkflowBase
    {
        public const string Id = "stage-timing-waited-child";

        protected override void Build(IWorkflowBuilder builder)
        {
            builder.WithDefinitionId(Id);
            builder.Root = new Recorder { Label = "waited" };
        }
    }

    public class FiredChild : WorkflowBase
    {
        public const string Id = "stage-timing-fired-child";

        protected override void Build(IWorkflowBuilder builder)
        {
            builder.WithDefinitionId(Id);
            builder.Root = new Recorder { Label = "fired" };
        }
    }

    /// <summary>Not a stage: records the stage it runs inside.</summary>
    public class Recorder : CodeActivity
    {
        public static readonly List<(string Label, string? Stage)> Seen = new();

        public string Label { get; set; } = "";

        protected override void Execute(ActivityExecutionContext context)
        {
            lock (Seen) Seen.Add((Label, RunStage.Current?.StageId));
        }
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly List<(string Body, string? Tenant)> _requests = new();

        public List<(string Type, JsonElement Body, string? Tenant)> Events()
        {
            lock (_requests)
                return _requests
                    .Where(r => r.Body.Contains("\"events\""))
                    .SelectMany(r => JsonDocument.Parse(r.Body).RootElement.GetProperty("events").EnumerateArray()
                        .Select(e => (e.GetProperty("eventType").GetString()!, e.Clone(), r.Tenant)))
                    .ToList();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            var tenant = request.Headers.TryGetValues("X-Tenant-Id", out var v) ? v.FirstOrDefault() : null;
            lock (_requests) _requests.Add((body, tenant));
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{\"ok\":true,\"persisted\":1}") };
        }
    }
}
