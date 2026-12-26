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
///     kept flow files, verifying flow wiring and receipts locally in seconds.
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
            PostgresKillHarness.CatalogDeliverPushThenPrFlowId,
            PostgresKillHarness.CatalogDeliverPrThenMergeFlowId,
            PostgresKillHarness.CatalogDeliverChildPushThenPrFlowId,
            PostgresKillHarness.CatalogDeliverParentPushThenPrFlowId,
            PostgresKillHarness.SampleMainFlowId,
            PostgresKillHarness.SamplePartFlowId,
            PostgresKillHarness.SampleTurnFlowId,
        });
    }

    [Test]
    public void Nested_script_fixture_specs_pass_CatalogFlowPolicy_ValidateSpec()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "BrainCell", "Fixtures", "nested-scripts");
        var specFiles = Directory.GetFiles(dir, "*.spec.json");
        specFiles.Should().HaveCount(3);
        foreach (var path in specFiles)
        {
            var id = Path.GetFileName(path)[..^".spec.json".Length];
            CatalogFlowPolicy.ValidateSpec(File.ReadAllText(path)).Should().BeEmpty(id);
        }
    }

    [Test]
    public void RealCellServerProcess_FormatAllowedFields_keeps_only_allowlisted_structured_tokens()
    {
        var raw = "[06:10:53 ERR] Request failed Password=supersecret Host=10.0.0.1 User=\"alice\" body={\"answer\":\"private\"} NpgsqlException 503 instance_unavailable";
        var safe = RealCellServerProcess.FormatAllowedFields(raw, fromStderr: false);
        safe.Should().Be("ts=06:10:53 level=ERR exception=NpgsqlException status=503 code=instance_unavailable");
        safe.Should().NotContain("supersecret").And.NotContain("10.0.0.1").And.NotContain("alice").And.NotContain("private");

        RealCellServerProcess.FormatAllowedFields("raw stderr line with secret=abc123", fromStderr: true)
            .Should().BeNull("lines with no allowlisted fields must be dropped completely");
    }

    [Test]
    public void RealCellServerProcess_TryParseBoundPort_reads_ephemeral_port_from_Kestrel_lifetime_line()
    {
        RealCellServerProcess.TryParseBoundPort("[09:12:34 INF] Now listening on: http://127.0.0.1:43219", out var p1).Should().BeTrue();
        p1.Should().Be(43219);
        RealCellServerProcess.TryParseBoundPort("Now listening on: http://127.0.0.1:5000", out var p2).Should().BeTrue();
        p2.Should().Be(5000);
        RealCellServerProcess.TryParseBoundPort("[09:12:34 WRN] unrelated line", out _).Should().BeFalse();
    }

    [Test]
    public async Task RewriteTimedWaitDeadlineJson_updates_directive_activity_context_and_delay_bookmark()
    {
        await using var sp = await BuildInMemoryCellAsync();
        var client = new InProcessBridgeClient(sp);
        var caller = new InternalCaller
        {
            TenantId = "7d1f6a52-3a51-4a5e-9a52-0b8d1d1a7c01",
            SeatId = "seat-local-timed",
            SeatTier = SeatTier.Pro,
            Pool = CellPool.Desktop,
        };
        var runId = $"local-timed-{Guid.NewGuid():N}";
        var atFirst = await MustOk(client.StartAsync(new InternalCellStartRequest
        {
            RunId = runId,
            Caller = caller,
            WorkflowId = PostgresKillHarness.CatalogTimedGateFlowId,
            Issue = new IssueContext { Title = "Timed gate rewrite check", Summary = string.Empty, Labels = new(), Language = "csharp" },
            ProtocolVersion = "v3",
            RunContext = new RunContext { DeviceId = "dev-rk-1", ThreadId = "t-local-timed", ProjectId = "proj-rk-1", Origin = RunOrigin.Chat },
            Capabilities = new() { BrainCellCapabilities.FullV3 },
        }));
        var atAsk = await MustOk(client.NextStepAsync(NextReq(caller, runId, atFirst, "first",
            new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer })));
        var wait = atAsk.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        using var scope = sp.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<Elsa.Workflows.Management.IWorkflowInstanceStore>();
        var serializer = scope.ServiceProvider.GetRequiredService<Elsa.Workflows.IWorkflowStateSerializer>();
        var payloadSerializer = scope.ServiceProvider.GetRequiredService<Elsa.Workflows.IPayloadSerializer>();
        var bmStore = scope.ServiceProvider.GetRequiredService<Elsa.Workflows.Runtime.IBookmarkStore>();

        var inst = (await store.FindManyAsync(new Elsa.Workflows.Management.Filters.WorkflowInstanceFilter { Id = atAsk.ElsaInstanceId })).Single();
        var stateJson = serializer.Serialize(inst.WorkflowState);
        var delayBm = (await bmStore.FindManyAsync(new Elsa.Workflows.Runtime.Filters.BookmarkFilter
        {
            WorkflowInstanceId = atAsk.ElsaInstanceId,
            Name = "Elsa.Delay",
        })).Single();
        var delayJson = payloadSerializer.Serialize(delayBm.Payload!);

        var newDeadlineMs = wait.ExpiresAtMs - 55_000;
        var (updatedStateJson, updatedDelayJson) = PostgresKillHarness.RewriteTimedWaitDeadlineJson(stateJson, delayJson, newDeadlineMs);

        var roundTripped = serializer.Deserialize(updatedStateJson);
        DesktopStepMailbox.Read(roundTripped.Properties[DesktopStepMailbox.DirectiveProperty])!.ExpiresAtMs.Should().Be(newDeadlineMs);
        roundTripped.ActivityExecutionContexts
            .SelectMany(c => c.Properties)
            .Where(kv => kv.Key == "Tamma:BrainCell:WaitExpiresAtMs")
            .Select(kv => Convert.ToInt64(kv.Value))
            .Should().ContainSingle().Which.Should().Be(newDeadlineMs);
        roundTripped.Bookmarks
            .Where(b => b.Name == "Elsa.Delay")
            .Select(b => ((Elsa.Scheduling.Bookmarks.DelayPayload)b.Payload!).ResumeAt.ToUnixTimeMilliseconds())
            .Should().ContainSingle().Which.Should().Be(newDeadlineMs);
        payloadSerializer.Deserialize<Elsa.Scheduling.Bookmarks.DelayPayload>(updatedDelayJson!).ResumeAt.ToUnixTimeMilliseconds()
            .Should().Be(newDeadlineMs);
    }

    [Test]
    public async Task Kept_fanout_flow_completes_in_memory_with_exact_zero_based_target_index_pairs()
    {
        await using var sp = await BuildInMemoryCellAsync();
        var client = new InProcessBridgeClient(sp);
        var caller = new InternalCaller
        {
            TenantId = "7d1f6a52-3a51-4a5e-9a52-0b8d1d1a7c01",
            SeatId = "seat-local-fanout",
            SeatTier = SeatTier.Pro,
            Pool = CellPool.Desktop,
        };
        var runId = $"local-fanout-{Guid.NewGuid():N}";
        var atList = await MustOk(client.StartAsync(new InternalCellStartRequest
        {
            RunId = runId,
            Caller = caller,
            WorkflowId = PostgresKillHarness.CatalogFanOutFlowId,
            Issue = new IssueContext { Title = "Local fanout check", Summary = string.Empty, Labels = new(), Language = "csharp" },
            ProtocolVersion = "v3",
            RunContext = new RunContext { DeviceId = "dev-rk-1", ThreadId = "t-local-fanout", ProjectId = "proj-rk-1", Origin = RunOrigin.Chat },
            Capabilities = new() { BrainCellCapabilities.FullV3, BrainCellCapabilities.ForEachFlows },
        }));
        var spawned = await MustOk(client.NextStepAsync(NextReq(caller, runId, atList, "list",
            new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Targets = 2 })));
        var body = spawned.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        body.Children.Select(c => (c.Target, Index: c.Inputs?["index"])).Should().BeEquivalentTo(
            new[] { ("target-0", "0"), ("target-1", "1") });
        body.Children.Should().OnlyContain(c => c.Inputs != null && c.Inputs["count"] == "2");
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
        var resumes = await FinishFlowAsync(flow, client, runId, afterAnswer, (wait.WaitId, flow.AcceptedChoice, flow.AcceptedBy));

        var evs = await client.EventsAsync(new InternalCellEventsRequest
        {
            RunId = runId,
            Caller = flow.Caller,
            ElsaInstanceId = start.ElsaInstanceId,
        });
        evs.Ok.Should().BeTrue(evs.SafeSummary);
        PostgresKillHarness.AssertCleanLedger(
            evs.Value!, flow.ExpectedStagesInOrder, flow.ExpectedHumanResumes,
            expectedResumes: resumes);
    }

    private static async Task<ElsaRuntimeHarness.Host> BuildInMemoryCellAsync()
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

        var sp = await ElsaRuntimeHarness.StartHostAsync(services);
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
