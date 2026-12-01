using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.Core;
using Tamma.ElsaServer.Workflows;
using Tamma.Activities.Tests.Workflows.DeadEnds;

namespace Tamma.Activities.Tests.ADL;

/// <summary>
/// "Finished" and "delivered" are separate observations: every attempt gets exactly one
/// CYCLE.OUTCOME.RECORDED (also on a fault), CYCLE.ENDED keeps its clean-end-only re-entry
/// meaning, and CYCLE.DELIVERY.ACKNOWLEDGED is written only after a confirmed delivery.
/// </summary>
[TestFixture]
[NonParallelizable]
public class CycleOutcomeTests
{
    private const string Tenant = "5e5e5e5e-4040-4040-4040-5e5e5e5e5e5e";

    [Test]
    public void Outcome_IsTheReportedReason_OrCancelledOrFaulted()
    {
        CycleOutcome.Classify(WorkflowSubStatus.Finished, "needsHuman").Should().Be("needsHuman");
        CycleOutcome.Classify(WorkflowSubStatus.Finished, null).Should().Be(CycleOutcome.Unreported);
        CycleOutcome.Classify(WorkflowSubStatus.Cancelled, "success").Should().Be(CycleOutcome.Cancelled);
        CycleOutcome.Classify(WorkflowSubStatus.Faulted, null).Should().Be(CycleOutcome.Faulted);
    }

    [Test]
    public void A_handoff_to_a_person_is_not_recorded_as_an_error()
    {
        CycleOutcome.Build(1, "r", null, "i", "needsHuman").Status.Should().Be("success");
        CycleOutcome.Build(1, "r", null, "i", "partial").Status.Should().Be("success");
        CycleOutcome.Build(1, "r", null, "i", "error").Status.Should().Be("error");
        CycleOutcome.Build(1, "r", null, "i", CycleOutcome.Faulted).Status.Should().Be("error");
    }

    [Test]
    public void OutcomeId_IsOnePerTenantAndAttempt()
    {
        var t = Guid.Parse(Tenant);
        CycleOutcome.EventId(t, "i-1").Should().Be(CycleOutcome.EventId(t, "i-1"));
        CycleOutcome.EventId(t, "i-1").Should().NotBe(CycleOutcome.EventId(t, "i-2"));
        CycleOutcome.EventId(t, "i-1").Should().NotBe(CycleOutcome.EventId(null, "i-1"));
    }

    [Test]
    public void ReEntry_StillTreatsOnlyTheOldMarkersAsTerminal()
    {
        CycleEvents.Terminal.Should().NotContain(CycleEvents.OutcomeRecorded,
            "a cancelled or faulted attempt must still look crashed to task re-entry");
        CycleEvents.Terminal.Should().NotContain(CycleEvents.DeliveryAcknowledged);
        CycleEvents.Terminal.Should().Contain(CycleEvents.Ended);
    }

    [Test]
    public async Task A_finished_attempt_records_its_reported_outcome_once_and_the_end_marker()
    {
        var api = await RunAsync<ReportedCycle>();

        var outcomes = api.Events.Where(e => e.Type == CycleEvents.OutcomeRecorded).ToList();
        outcomes.Should().ContainSingle();
        outcomes[0].Outcome.Should().Be("needsHuman");
        outcomes[0].Id.Should().Be(CycleOutcome.EventId(Guid.Parse(Tenant), outcomes[0].InstanceId!));
        api.Events.Should().ContainSingle(e => e.Type == CycleEvents.Ended);
        api.Events.Should().NotContain(e => e.Type == CycleEvents.DeliveryAcknowledged,
            "finishing is not delivering");
    }

    [Test]
    public async Task A_faulted_attempt_records_a_faulted_outcome_and_no_end_marker()
    {
        var api = await RunAsync<FaultingCycle>();

        api.Events.Where(e => e.Type == CycleEvents.OutcomeRecorded).Should().ContainSingle()
            .Which.Outcome.Should().Be(CycleOutcome.Faulted);
        api.Events.Should().NotContain(e => e.Type == CycleEvents.Ended,
            "a faulted attempt still looks crashed to re-entry");
    }

    [Test]
    public async Task An_attempt_that_faults_before_storing_its_identity_still_records_one_outcome()
    {
        var api = await RunAsync<EarlyFaultCycle>(new Dictionary<string, object>
        {
            ["issueNumber"] = 9, ["repository"] = "acme/widgets", ["tenantId"] = Tenant,
        });

        var outcome = api.Events.Where(e => e.Type == CycleEvents.OutcomeRecorded).Should().ContainSingle().Subject;
        outcome.Outcome.Should().Be(CycleOutcome.Faulted);
        outcome.Id.Should().Be(CycleOutcome.EventId(Guid.Parse(Tenant), outcome.InstanceId!));
        api.Events.Should().NotContain(e => e.Type == CycleEvents.Ended);
    }

    [Test]
    public void The_cycle_acknowledges_delivery_only_after_the_platform_confirmed_it()
    {
        var g = new FlowGraph(new SingleIssueCycleWorkflow());
        g.Sources("AckAnswerDelivered").Should().Equal("QuestionAnswerPostedOk");
        g.HasEdge("QuestionAnswerPostedOk", "AckAnswerDelivered", "True").Should().BeTrue();
        g.Sources("AckResolvedDelivered").Should().Equal("PostResolvedOk");
        g.HasEdge("PostResolvedOk", "AckResolvedDelivered", "True").Should().BeTrue();
        g.Reachable("CloseIssueOk", "False").Should().NotContain("AckResolvedDelivered");
        g.Sources("AckPartialDelivered").Should().Equal("PartialDeliveryNoticeOk");
        g.HasEdge("PartialDeliveryNoticeOk", "AckPartialDelivered", "True").Should().BeTrue();

        foreach (var failing in new[] { "EmitStepFailed", "ReportMergeRejected", "ReportNeedsHuman", "ReportDeferred" })
            g.Reachable(failing).Should().NotContain(new[] { "AckAnswerDelivered", "AckResolvedDelivered", "AckPartialDelivered" });
    }

    // ── harness: real Elsa runner + the real handler + a fake engine-events API ──

    private static async Task<RecordingApi> RunAsync<TWorkflow>(IDictionary<string, object>? input = null) where TWorkflow : IWorkflow, new()
    {
        var api = new RecordingApi();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElsa(elsa =>
        {
            elsa.AddActivity<SetCycleActivity>();
            elsa.AddActivity<BoomActivity>();
            elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:ApiUrl"] = "http://tamma.test" })
            .Build();
        services.AddSingleton(_ => new Tamma.Activities.LlmCall.TammaApiClient(
            new HttpClient(api), NullLogger<Tamma.Activities.LlmCall.TammaApiClient>.Instance, config));

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IWorkflowRunner>().RunAsync<TWorkflow>(
            new Elsa.Workflows.Options.RunWorkflowOptions { Input = input });
        return api;
    }

    private sealed class ReportedCycle : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = CycleEndedNotificationHandler.CycleDefinitionId;
            builder.Root = new Sequence { Activities = { new SetCycleActivity() } };
        }
    }

    private sealed class EarlyFaultCycle : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = CycleEndedNotificationHandler.CycleDefinitionId;
            builder.Root = new Sequence { Activities = { new BoomActivity() } };
        }
    }

    private sealed class FaultingCycle : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = CycleEndedNotificationHandler.CycleDefinitionId;
            builder.Root = new Sequence { Activities = { new SetCycleActivity(), new BoomActivity() } };
        }
    }

    [Elsa.Workflows.Attributes.Activity("Tamma.Tests", "Set Cycle", "Test-only: saves the identity and a reported reason")]
    public sealed class SetCycleActivity : CodeActivity
    {
        protected override void Execute(ActivityExecutionContext context)
        {
            CycleEndedNotificationHandler.RememberCycle(context.WorkflowExecutionContext.Properties, 7, "acme/widgets", Tenant);
            context.WorkflowExecutionContext.Output["exitReason"] = "needsHuman";
        }
    }

    [Elsa.Workflows.Attributes.Activity("Tamma.Tests", "Boom", "Test-only: faults")]
    public sealed class BoomActivity : CodeActivity
    {
        protected override void Execute(ActivityExecutionContext context) => throw new InvalidOperationException("boom");
    }

    private sealed record Sent(string Type, Guid Id, string? Outcome, string? InstanceId);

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
                    string? outcome = null;
                    if (e.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object && d.TryGetProperty("outcome", out var o))
                        outcome = o.GetString();
                    var instance = e.TryGetProperty("workflowInstanceId", out var w) ? w.GetString() : null;
                    Events.Enqueue(new Sent(e.GetProperty("eventType").GetString()!, e.GetProperty("id").GetGuid(), outcome, instance));
                }
            }
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{\"ok\":true}") };
        }
    }
}
