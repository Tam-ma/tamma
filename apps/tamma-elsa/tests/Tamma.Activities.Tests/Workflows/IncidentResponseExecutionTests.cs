using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.State;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.Core;
using Tamma.Activities.Documents;
using Tamma.Activities.Incidents;
using Tamma.Activities.LlmCall;
using Tamma.Core.Deploy;
using Tamma.Core.Incidents;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 41-22 — runs the REAL <see cref="IncidentResponseWorkflow"/> on Elsa's runtime with stub
/// stage workflows (each answers as if its document was accepted or not), a stub
/// <c>emergency-rollback</c>, and a fake deploy history. Covers the order of the stages, when a
/// rollback is asked for, that a re-entered incident does not ask twice, and that a failed stage
/// stops the run loudly. The stage bindings' own lifecycles are covered by their structure tests
/// and by the document-lifecycle suites.
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(ElsaRuntimeHarness.Category)]
public class IncidentResponseExecutionTests
{
    private const string Tenant = "41224122-4122-4122-4122-412241224122";
    private const string Repo = "acme/shop";
    private const string IncidentId = "acme/shop#7";

    private const string PlanWithoutRollback =
        """{"tasks":[{"id":"T1","description":"Turn off the flag","files":["ops://flags/checkout-v2"],"dependsOn":[],"testing":"flag off"}]}""";

    private const string PlanWithRollback =
        """{"tasks":[{"id":"T1","description":"Page on-call","files":["ops://page/checkout"],"dependsOn":[],"testing":"acked"},{"id":"T2","description":"Roll production back","files":["ops://deploy/rollback"],"dependsOn":["T1"],"testing":"errors back to normal"}]}""";

    private static readonly ConcurrentQueue<(string Definition, Dictionary<string, object> Input)> Calls = new();
    private static readonly ConcurrentDictionary<string, string> StageStatus = new();
    private static volatile string _planJson = PlanWithoutRollback;
    private static volatile string _rollbackStatus = EmergencyRollback.Status.RolledBack;

    [SetUp]
    public void SetUp()
    {
        while (Calls.TryDequeue(out _)) { }
        StageStatus.Clear();
        _planJson = PlanWithoutRollback;
        _rollbackStatus = EmergencyRollback.Status.RolledBack;
    }

    [Test]
    public async Task APlanWithoutARollback_RunsTheThreeStagesInOrder_AndResolves()
    {
        var api = new FakeApi();
        await using var provider = await BuildHostAsync(api, new FakeHistory());

        var state = await RunAsync(provider);

        state.Output["status"].Should().Be(IncidentResponseWorkflow.StatusResolved);
        state.Output["rollbackDisposition"].Should().Be(IncidentResponse.Disposition.None);
        state.Output["postmortemDocumentId"].Should().Be("incident-postmortem-doc");
        Definitions().Should().Equal("incident-diagnosis", "incident-response-plan", "incident-postmortem");
        Calls.All(c => (string)c.Input["incidentId"] == IncidentId).Should().BeTrue("every stage works on one incident");
        ((string)Input("incident-postmortem")["rollbackSummary"]).Should().Contain("no rollback");
        api.EventTypes().Should().ContainInOrder(IncidentEvents.ResponseStarted, IncidentEvents.ResponseResolved)
            .And.NotContain(IncidentEvents.RollbackRequested);
    }

    [Test]
    public async Task APlanThatAsksForARollback_StartsEmergencyRollback_BeforeThePostmortem()
    {
        _planJson = PlanWithRollback;
        var api = new FakeApi();
        await using var provider = await BuildHostAsync(api, new FakeHistory());

        var state = await RunAsync(provider);

        state.Output["status"].Should().Be(IncidentResponseWorkflow.StatusResolved);
        state.Output["rollbackDisposition"].Should().Be(EmergencyRollback.Status.RolledBack);
        Definitions().Should().Equal("incident-diagnosis", "incident-response-plan", "emergency-rollback", "incident-postmortem");

        var rollback = Input("emergency-rollback");
        rollback["correlationId"].Should().Be(IncidentResponse.RollbackCorrelationId(IncidentId));
        ((string)rollback["reason"]).Should().Contain("T2: Roll production back");
        rollback.Keys.Should().NotContain("requireApproval", "emergency-rollback always waits for a person");
        ((string)Input("incident-postmortem")["rollbackSummary"]).Should().Contain("rolled back");
        api.EventTypes().Should().ContainInOrder(IncidentEvents.ResponseStarted, IncidentEvents.RollbackRequested, IncidentEvents.ResponseResolved);
    }

    [Test]
    public async Task ARejectedRollback_StillGetsAPostmortem_AndIsRecorded()
    {
        _planJson = PlanWithRollback;
        _rollbackStatus = EmergencyRollback.Status.Rejected;
        await using var provider = await BuildHostAsync(new FakeApi(), new FakeHistory());

        var state = await RunAsync(provider);

        state.Output["status"].Should().Be(IncidentResponseWorkflow.StatusResolved);
        state.Output["rollbackDisposition"].Should().Be(EmergencyRollback.Status.Rejected);
        ((string)Input("incident-postmortem")["rollbackSummary"]).Should().Contain("did not happen").And.Contain("rejected");
    }

    [Test]
    public async Task ARollbackAlreadyDoneForThisIncident_IsNotAskedForAgain()
    {
        _planJson = PlanWithRollback;
        var api = new FakeApi();
        var earlier = new DeployHistoryEvent(9, "e9", RollbackTarget.RollbackSuccessType,
            new Dictionary<string, string> { ["repository"] = Repo },
            new Dictionary<string, string> { ["correlationId"] = IncidentResponse.RollbackCorrelationId(IncidentId) });
        await using var provider = await BuildHostAsync(api, new FakeHistory(earlier));

        var state = await RunAsync(provider);

        state.Output["rollbackDisposition"].Should().Be(IncidentResponse.Disposition.AlreadyRolledBack);
        Definitions().Should().NotContain("emergency-rollback");
        api.EventTypes().Should().Contain(IncidentEvents.RollbackSkipped).And.NotContain(IncidentEvents.RollbackRequested);
    }

    [Test]
    public async Task ADiagnosisThatIsNotAccepted_StopsTheRun_Loudly()
    {
        StageStatus["incident-diagnosis"] = "escalated";
        var api = new FakeApi();
        await using var provider = await BuildHostAsync(api, new FakeHistory());

        var state = await RunAsync(provider);

        state.Output["status"].Should().Be(IncidentResponseWorkflow.StatusFailed);
        state.Output["failedStage"].Should().Be("diagnosis");
        Definitions().Should().Equal("incident-diagnosis");
        api.EventTypes().Should().Contain(IncidentEvents.ResponseFailed).And.NotContain(IncidentEvents.ResponseResolved);
    }

    [Test]
    public async Task APostmortemThatIsNotAccepted_EndsFailed_AfterTheRollback()
    {
        _planJson = PlanWithRollback;
        StageStatus["incident-postmortem"] = "rejected";
        await using var provider = await BuildHostAsync(new FakeApi(), new FakeHistory());

        var state = await RunAsync(provider);

        state.Output["status"].Should().Be(IncidentResponseWorkflow.StatusFailed);
        state.Output["failedStage"].Should().Be("postmortem");
        state.Output["rollbackDisposition"].Should().Be(EmergencyRollback.Status.RolledBack);
    }

    // ── host ──

    private static List<string> Definitions() => Calls.Select(c => c.Definition).ToList();

    private static Dictionary<string, object> Input(string definition) => Calls.Single(c => c.Definition == definition).Input;

    private static Task<WorkflowState> RunAsync(IServiceProvider provider)
        => ElsaRuntimeHarness.RunUntilDoneAsync(provider, IncidentResponseWorkflow.DefinitionId, new Dictionary<string, object>
        {
            ["repository"] = Repo,
            ["issueNumber"] = 7,
            ["tenantId"] = Tenant,
            ["workItemJson"] = """{"title":"checkout returns 500"}""",
        }, TimeSpan.FromSeconds(30));

    private static async Task<ServiceProvider> BuildHostAsync(FakeApi api, FakeHistory history)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDeployHistoryReader>(history);
        services.AddSingleton<ILifecycleReEntryService, NullLifecycleReEntryService>();
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowRuntime();
            elsa.AddWorkflow<IncidentResponseWorkflow>();
            elsa.AddWorkflow<StubDiagnosis>();
            elsa.AddWorkflow<StubPlan>();
            elsa.AddWorkflow<StubPostmortem>();
            elsa.AddWorkflow<StubEmergencyRollback>();
            elsa.AddActivity<ComputeReEntryPositionActivity>();
            elsa.AddActivity<EmitDomainLifecycleEventActivity>();
            elsa.AddActivity<FindIncidentRollbackActivity>();
            elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:ApiUrl"] = "http://tamma-api.test" })
            .Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton(_ => new TammaApiClient(
            new HttpClient(api) { BaseAddress = new Uri("http://tamma-api.test") },
            NullLogger<TammaApiClient>.Instance, config));

        var provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(provider);
        return provider;
    }

    /// <summary>A stage stub: records its input and answers like a stage binding whose document
    /// was accepted (<c>status = completed</c>), unless <see cref="StageStatus"/> says otherwise.</summary>
    private abstract class StubStage(string definitionId) : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = definitionId;
            builder.Version = 1;
            builder.Root = new Sequence
            {
                Activities =
                {
                    new SetOutput
                    {
                        OutputName = new("status"),
                        OutputValue = new(ctx =>
                        {
                            var input = ctx.GetWorkflowExecutionContext().Input
                                .ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() is { } v ? (object)v : "");
                            Calls.Enqueue((definitionId, input));
                            return (object)Status();
                        }),
                    },
                    new SetOutput { OutputName = new("documentId"), OutputValue = new(_ => (object)(definitionId + "-doc")) },
                    new SetOutput { OutputName = new("documentJson"), OutputValue = new(_ => (object)(definitionId == "incident-response-plan" ? _planJson : "{}")) },
                    new SetOutput { OutputName = new("error"), OutputValue = new(_ => (object)(Status() == "completed" ? "" : $"{definitionId} was {Status()}")) },
                },
            };
        }

        protected virtual string Status() => StageStatus.TryGetValue(definitionId, out var s) ? s : "completed";
    }

    private sealed class StubDiagnosis() : StubStage("incident-diagnosis");
    private sealed class StubPlan() : StubStage("incident-response-plan");
    private sealed class StubPostmortem() : StubStage("incident-postmortem");

    private sealed class StubEmergencyRollback() : StubStage("emergency-rollback")
    {
        protected override string Status() => _rollbackStatus;
    }

    private sealed class FakeHistory(DeployHistoryEvent? e = null) : IDeployHistoryReader
    {
        public Task<IReadOnlyList<DeployHistoryEvent>> ReadAsync(Guid? tenantId, string repository, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<DeployHistoryEvent>>(e is null ? [] : [e]);
    }

    /// <summary>Captures every event batch the engine posts.</summary>
    private sealed class FakeApi : HttpMessageHandler
    {
        private readonly List<string> _bodies = new();

        public List<string?> EventTypes()
        {
            lock (_bodies) return ElsaRuntimeHarness.EventsIn(_bodies).Select(e => e.GetProperty("eventType").GetString()).ToList();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is not null ? await request.Content.ReadAsStringAsync(ct) : "";
            if (body.Length > 0) lock (_bodies) _bodies.Add(body);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json") };
        }
    }
}
