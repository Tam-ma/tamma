using Elsa.Extensions;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;
using static Tamma.Activities.Tests.BrainCell.RealKill.RealKillScenarioRunner;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>
/// Fast, database-free validation that:
/// (1) Every flow in <see cref="PostgresKillHarness.BuildAllTestFlows"/> passes the exact
///     <see cref="BrainFlowValidator"/> and <see cref="BrainFlowSubflows.Check"/> checks run by a
///     real <c>Tamma.ElsaServer</c> process when loading its kept flow set;
/// (2) Every real-kill flow driver completes its full happy path in-memory against those exact
///     kept flow files, so wiring or receipt faults fail locally in seconds without CI.
/// </summary>
[TestFixture]
public class RealKillFlowValidationTests
{
    [Test]
    public void Every_real_kill_flow_passes_BrainFlowValidator_and_BrainFlowSubflows_Check()
    {
        var files = PostgresKillHarness.BuildAllTestFlows();
        var services = BrainFlowLoader.PrivateServices();
        var failures = new List<string>();

        foreach (var file in files)
        {
            var (parsed, problems) = BrainFlowValidator.Read(file.Json, $"{file.FlowId}/{file.Version}.json", services);
            if (parsed is null || problems.Count > 0)
                failures.Add($"{file.Key}: {string.Join("; ", problems.Select(p => $"{p.Rule}: {p.Detail}"))}");
        }

        failures.Should().BeEmpty("every kept test flow must pass the real server's BrainFlowValidator");

        var (usable, refused) = BrainFlowSubflows.Check(files, CellPool.Desktop);
        refused.SelectMany(r => r.Problems.Select(p => $"{r.File.Key}: {p.Rule}: {p.Detail}"))
            .Should().BeEmpty("no kept test flow may be refused by BrainFlowSubflows.Check");
        usable.Select(f => f.FlowId).Should().Contain(new[]
        {
            DesktopCyclePolicy.RootWorkflowId,
            DesktopCyclePolicy.ChildWorkflowId,
            DesktopCodingPolicy.WorkflowId,
            DesktopDebugPolicy.WorkflowId,
            DesktopRequirementsPolicy.WorkflowId,
            DesktopTriagePolicy.WorkflowId,
            PostgresKillHarness.CatalogBasicFlowId,
            PostgresKillHarness.CatalogFanOutFlowId,
            PostgresKillHarness.CatalogChildFlowId,
            PostgresKillHarness.CatalogNestedRootFlowId,
            PostgresKillHarness.CatalogNestedMidFlowId,
            PostgresKillHarness.CatalogNestedLeafFlowId,
            PostgresKillHarness.CatalogTimedGateFlowId,
            PostgresKillHarness.CatalogDeliverRootFlowId,
            PostgresKillHarness.CatalogDeliverParentFlowId,
            PostgresKillHarness.CatalogDeliverChildFlowId,
            PostgresKillHarness.CatalogDeliverFanOutFlowId,
            PostgresKillHarness.CatalogDeliverLeafPushFlowId,
            PostgresKillHarness.CatalogDeliverLeafPrFlowId,
            PostgresKillHarness.CatalogDeliverLeafMergeFlowId,
            PostgresKillHarness.CatalogDeliverParentPrFlowId,
            PostgresKillHarness.CatalogDeliverParentMergeFlowId,
        });
    }

    [TestCase("desktop-coding")]
    [TestCase("desktop-debug")]
    [TestCase("desktop-requirements")]
    [TestCase("desktop-triage")]
    [TestCase("kill-catalog-basic")]
    public async Task Kept_flow_completes_happy_path_in_memory_without_database(string flowName)
    {
        var flow = flowName switch
        {
            "desktop-coding" => CodingRealKillTests.Spec,
            "desktop-debug" => DebugRealKillTests.Spec,
            "desktop-requirements" => RequirementsRealKillTests.Spec,
            "desktop-triage" => TriageRealKillTests.Spec,
            "kill-catalog-basic" => CatalogBasicRealKillTests.Spec,
            _ => throw new ArgumentOutOfRangeException(nameof(flowName), flowName, null),
        };
        await using var sp = await BuildInMemoryCellAsync();
        var client = new InProcessBridgeClient(sp);
        var runId = $"local-{flow.ShortName}-{Guid.NewGuid():N}";

        var start = await flow.StartAsync(client, runId, $"t-{flow.ShortName}");
        var (atStep, stageId, receipt) = await flow.PrepareTransitionToQuestionAsync(client, runId, start);
        var atWait = await MustOk(client.NextStepAsync(NextReq(flow.Caller, runId, atStep, stageId, receipt)));
        var wait = ExpectAwaitHuman(atWait, flow.QuestionStageId);
        flow.AssertQuestion?.Invoke(wait);
        var afterAnswer = await MustOk(client.RespondAsync(
            RespondReq(flow.Caller, runId, atWait, wait.WaitId, flow.AcceptedChoice, flow.AcceptedBy, flow.AcceptedAnswerText)));
        flow.AssertDirectiveAfterQuestion?.Invoke(afterAnswer);
        await flow.FinishAfterQuestionAsync(client, runId, afterAnswer);

        var evs = await client.EventsAsync(new InternalCellEventsRequest
        {
            RunId = runId,
            Caller = flow.Caller,
            ElsaInstanceId = start.ElsaInstanceId,
        });
        evs.Ok.Should().BeTrue(evs.SafeSummary);
        PostgresKillHarness.AssertCleanLedger(
            evs.Value!, flow.ExpectedStagesInOrder, flow.ExpectedHumanResumes,
            expectedResume: (wait.WaitId, flow.AcceptedChoice, flow.AcceptedBy));
    }

    private static async Task<ServiceProvider> BuildInMemoryCellAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true,
            Pool = CellPool.Desktop,
            CellId = "local-inmem-cell",
            Key = new byte[32],
            PackVersion = "tamma-elsa@local-check",
            EnableFullV3 = true,
            ResumeUnclaimed = true,
        });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();

        var sp = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(sp);
        var seeder = new WorkflowSeeder(
            sp.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(),
            NullLogger<WorkflowSeeder>.Instance,
            sp.GetRequiredService<BrainCellOptions>());
        await seeder.SeedLocalFlowsAsync(
            PostgresKillHarness.BuildAllTestFlows(),
            sp.GetRequiredService<BrainFlowStoreState>());
        return sp;
    }

    private sealed class InProcessBridgeClient(IServiceProvider sp) : IBridgeClient
    {
        private async Task<BridgeHttpResponse<T>> CallAsync<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> fn)
            where T : class
        {
            using var scope = sp.CreateScope();
            var res = await fn(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()).ConfigureAwait(false);
            return new BridgeHttpResponse<T>(res.StatusCode, res.Value, res.Error, res.Reason);
        }

        public Task<BridgeHttpResponse<InternalCellDirectiveResponse>> StartAsync(InternalCellStartRequest req, CancellationToken ct = default)
            => CallAsync(b => b.StartAsync(req, ct));
        public Task<BridgeHttpResponse<InternalCellDirectiveResponse>> NextStepAsync(InternalCellNextStepRequest req, CancellationToken ct = default)
            => CallAsync(b => b.NextStepAsync(req, ct));
        public Task<BridgeHttpResponse<InternalCellDirectiveResponse>> RespondAsync(InternalCellRespondRequest req, CancellationToken ct = default)
            => CallAsync(b => b.RespondAsync(req, ct));
        public Task<BridgeHttpResponse<InternalCellDirectiveResponse>> ContinueAsync(InternalCellContinueRequest req, CancellationToken ct = default)
            => CallAsync(b => b.ContinueAsync(req, ct));
        public Task<BridgeHttpResponse<ActiveRunsResponse>> ActiveAsync(InternalCellActiveRequest req, CancellationToken ct = default)
            => CallAsync(b => b.ActiveAsync(req, ct));
        public Task<BridgeHttpResponse<RunEventsResponse>> EventsAsync(InternalCellEventsRequest req, CancellationToken ct = default)
            => CallAsync(b => b.EventsAsync(req, ct));
        public Task<BridgeHttpResponse<InternalCellDirectiveResponse>> CancelAsync(InternalCellCancelRequest req, CancellationToken ct = default)
            => CallAsync(b => b.CancelAsync(req, ct));
    }
}
