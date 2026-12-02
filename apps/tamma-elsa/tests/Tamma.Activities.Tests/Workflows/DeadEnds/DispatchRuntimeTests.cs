using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.Runtime.Responses;
using Elsa.Workflows.Runtime.Requests;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.Core;

namespace Tamma.Activities.Tests.Workflows.DeadEnds;

/// <summary>
/// Runs <see cref="DispatchCycleActivity"/> inside a real Elsa workflow and reads the events
/// it sends: a dispatch that does not start is <c>ADL.CYCLE.DISPATCH.FAILED</c>
/// (failed_to_start), a dispatch that does is <c>.COMPLETED</c> (scheduled), and both carry
/// the stable dispatch key and the child instance id that the cycle's outcome row matches.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
[NonParallelizable]
public class DispatchRuntimeTests
{
    private const string Tenant = "7a7a7a7a-4040-4040-4040-7a7a7a7a7a7a";

    [Test]
    public async Task A_dispatch_that_throws_is_reported_as_failed_to_start()
    {
        var events = await RunDispatchAsync(new FakeDispatcher(_ => throw new InvalidOperationException("queue unavailable")));

        var failed = events.Should().ContainSingle(e => e.Type == "ADL.CYCLE.DISPATCH.FAILED").Subject;
        failed.Data.GetProperty("dispatchStatus").GetString().Should().Be(DetachedDispatch.StatusFailedToStart);
        failed.Error.Should().Contain("queue unavailable");
        events.Should().NotContain(e => e.Type == "ADL.CYCLE.DISPATCH.COMPLETED");
    }

    [Test]
    public async Task A_dispatch_the_dispatcher_rejects_is_reported_as_failed_to_start()
    {
        var events = await RunDispatchAsync(new FakeDispatcher(_ => new DispatchWorkflowResponse(new Elsa.Workflows.Exceptions.FaultException("Unknown channel", "dispatch", "rejected", "no such channel"))));
        events.Should().ContainSingle(e => e.Type == "ADL.CYCLE.DISPATCH.FAILED");
    }

    [Test]
    public async Task An_accepted_dispatch_is_reported_as_scheduled_with_its_key_and_child()
    {
        var dispatcher = new FakeDispatcher(_ => new DispatchWorkflowResponse(null));
        var events = await RunDispatchAsync(dispatcher);

        var ok = events.Should().ContainSingle(e => e.Type == "ADL.CYCLE.DISPATCH.COMPLETED").Subject;
        ok.Data.GetProperty("dispatchStatus").GetString().Should().Be(DetachedDispatch.StatusScheduled);
        ok.Tags["dispatchKey"].Should().Be(DetachedDispatch.CycleKey(Guid.Parse(Tenant), "acme/widgets", 42));
        ok.Tags["childInstanceId"].Should().Be(dispatcher.Requests.Single().InstanceId);
        dispatcher.Requests.Single().CorrelationId.Should().Be(dispatcher.Requests.Single().InstanceId,
            "the run correlation stays per attempt (governance grants are scoped by it)");
    }

    // ── harness ──────────────────────────────────────────────────────

    private sealed record Sent(string Type, string? Error, JsonElement Data, Dictionary<string, string?> Tags);

    private static async Task<List<Sent>> RunDispatchAsync(FakeDispatcher dispatcher)
    {
        var api = new RecordingApi();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElsa(elsa =>
        {
            elsa.AddWorkflow<CycleStub>();
            elsa.AddWorkflow<Dispatcher>();
            elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:ApiUrl"] = "http://tamma.test" }).Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton(_ => new Tamma.Activities.LlmCall.TammaApiClient(
            new HttpClient(api), NullLogger<Tamma.Activities.LlmCall.TammaApiClient>.Instance, config));
        services.AddSingleton<IWorkflowDispatcher>(dispatcher);

        await using var provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(provider);
        await ElsaRuntimeHarness.RunUntilDoneAsync(provider, "dispatch-cycle-probe", new Dictionary<string, object>());
        await ElsaRuntimeHarness.UntilAsync(() => api.Events.Any(e => e.Type.StartsWith("ADL.CYCLE.DISPATCH.", StringComparison.Ordinal)
                                                                    && !e.Type.EndsWith(".STARTED", StringComparison.Ordinal)),
            "the dispatch end event");
        return api.Events.ToList();
    }

    /// <summary>A published "single-issue-cycle" so the version lookup succeeds; the fake dispatcher decides the rest.</summary>
    private sealed class CycleStub : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = "single-issue-cycle";
            builder.Root = new Sequence();
        }
    }

    private sealed class Dispatcher : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = "dispatch-cycle-probe";
            builder.Root = new Sequence
            {
                Activities =
                {
                    new DispatchCycleActivity
                    {
                        Repository = new("acme/widgets"),
                        WorkItemJson = new("{\"number\":42}"),
                        IssueNumber = new(42),
                        BotAssignee = new("tamma-bot"),
                        BaseBranch = new("main"),
                        TenantId = new(Tenant),
                    },
                },
            };
        }
    }

    private sealed class FakeDispatcher(Func<DispatchWorkflowDefinitionRequest, DispatchWorkflowResponse> onDispatch) : IWorkflowDispatcher
    {
        public ConcurrentQueue<DispatchWorkflowDefinitionRequest> Requests { get; } = new();

        public Task<DispatchWorkflowResponse> DispatchAsync(DispatchWorkflowDefinitionRequest request, DispatchWorkflowOptions options, CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(request);
            return Task.FromResult(onDispatch(request));
        }

        public Task<DispatchWorkflowResponse> DispatchAsync(DispatchWorkflowInstanceRequest request, DispatchWorkflowOptions options, CancellationToken cancellationToken = default)
            => Task.FromResult(new DispatchWorkflowResponse(null));

        public Task<DispatchWorkflowResponse> DispatchAsync(DispatchTriggerWorkflowsRequest request, DispatchWorkflowOptions options, CancellationToken cancellationToken = default)
            => Task.FromResult(new DispatchWorkflowResponse(null));

        public Task<DispatchWorkflowResponse> DispatchAsync(DispatchResumeWorkflowsRequest request, DispatchWorkflowOptions options, CancellationToken cancellationToken = default)
            => Task.FromResult(new DispatchWorkflowResponse(null));
    }

    private sealed class RecordingApi : HttpMessageHandler
    {
        public ConcurrentQueue<Sent> Events { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/api/engine/events", StringComparison.Ordinal) && request.Content is not null)
            {
                using var doc = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
                foreach (var e in doc.RootElement.GetProperty("events").EnumerateArray())
                {
                    var tags = new Dictionary<string, string?>();
                    if (e.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Object)
                        foreach (var p in t.EnumerateObject()) tags[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.ToString();
                    Events.Enqueue(new Sent(
                        e.GetProperty("eventType").GetString()!,
                        e.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String ? err.GetString() : null,
                        e.TryGetProperty("data", out var d) ? d.Clone() : default,
                        tags));
                }
            }
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{\"ok\":true}") };
        }
    }
}
