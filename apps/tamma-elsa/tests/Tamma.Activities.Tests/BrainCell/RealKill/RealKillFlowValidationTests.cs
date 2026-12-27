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
            PostgresKillHarness.SampleTaskFlowId,
            PostgresKillHarness.SampleTaskInnerFlowId,
            PostgresKillHarness.SampleOuterFlowId,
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
    public async Task RealCellServerProcess_TryParseSweepSummaries_parses_real_lines_and_rejects_partial_or_unrelated_lines()
    {
        RealCellServerProcess.TryParseRetentionSweepSummary(
            "[12:00:00 INF] Desktop run retention deleted 3 workflow instance(s); 0 expired run(s) were busy and 0 failed, left for the next sweep.",
            out var deleted, out var busy, out var retFailed).Should().BeTrue();
        (deleted, busy, retFailed).Should().Be((3L, 0L, 0L));

        RealCellServerProcess.TryParseParkedSweepSummary(
            "[12:00:01 INF] Brain cell parked-run sweep closed 1 run(s) run_expired; 0 failed, left for the next sweep.",
            out var closed, out var parkedFailed).Should().BeTrue();
        (closed, parkedFailed).Should().Be((1, 0));

        // Partial/startup lines (not completed sweep summaries) must not match.
        RealCellServerProcess.TryParseRetentionSweepSummary(
            "[12:00:00 INF] Desktop run retention on: deleting runs idle for 46h", out _, out _, out _).Should().BeFalse();
        RealCellServerProcess.TryParseParkedSweepSummary(
            "[12:00:00 INF] Brain cell parked-run deadline on: closing runs parked at a client step", out _, out _).Should().BeFalse();

        // Waiting for a sweep summary that never arrives (simulating an unfinished sweep) must time out.
        var never = new TaskCompletionSource<(int Closed, int Failed)>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<Task> waitUnswept = () => RealCellServerProcess.WaitForSummaryCoreAsync(
            never.Task, "parked-run sweep summary", TimeSpan.FromMilliseconds(150), () => null, () => "(none)");
        await waitUnswept.Should().ThrowAsync<TimeoutException>();
    }

    [Test]
    public void Nested_script_active_tree_and_finished_child_helpers_reject_leaked_executable_steps()
    {
        var tracker = new CatalogScriptRealKillTests.StepTracker();
        var leakedStep = new InternalStep
        {
            StageId = "work",
            Role = BrainRole.Developer,
            RecommendedTier = ModelTier.Balanced,
            Brief = "brief",
            AcceptanceChecks = new(),
            ExactCalls = new(),
        };

        var activeWithExecutableGrandchild = new ActiveRunDto
        {
            RunId = "r-1",
            ElsaInstanceId = "main-1",
            WorkflowId = PostgresKillHarness.SampleMainFlowId,
            WorkflowVersion = "sample-main@1.0.0",
            StageId = "ask_part",
            StageLabel = "Ask",
            WaitingFor = "children",
            BookmarkToken = "bm-main",
            Children = new()
            {
                new ActiveRunDto
                {
                    RunId = "r-1",
                    ElsaInstanceId = "part-1",
                    WorkflowId = PostgresKillHarness.SamplePartFlowId,
                    WorkflowVersion = "sample-part@1.0.0",
                    StageId = "draft_turn",
                    StageLabel = "Draft",
                    WaitingFor = "children",
                    BookmarkToken = "bm-part",
                    Children = new()
                    {
                        new ActiveRunDto
                        {
                            RunId = "r-1",
                            ElsaInstanceId = "turn-1",
                            WorkflowId = PostgresKillHarness.SampleTurnFlowId,
                            WorkflowVersion = "sample-turn@1.0.0",
                            StageId = "work",
                            StageLabel = "Work",
                            WaitingFor = "step",
                            BookmarkToken = "bm-turn",
                            Decision = new InternalCellDecision.Execute(leakedStep),
                        },
                    },
                },
            },
        };

        var cleanActiveTree = new ActiveRunDto
        {
            RunId = "r-1",
            ElsaInstanceId = "main-1",
            WorkflowId = PostgresKillHarness.SampleMainFlowId,
            WorkflowVersion = "sample-main@1.0.0",
            StageId = "ask_part",
            StageLabel = "Ask",
            WaitingFor = "children",
            BookmarkToken = "bm-main",
            Children = new()
            {
                new ActiveRunDto
                {
                    RunId = "r-1",
                    ElsaInstanceId = "part-1",
                    WorkflowId = PostgresKillHarness.SamplePartFlowId,
                    WorkflowVersion = "sample-part@1.0.0",
                    StageId = "draft_turn",
                    StageLabel = "Draft",
                    WaitingFor = "children",
                    BookmarkToken = "bm-part",
                    Children = new()
                    {
                        new ActiveRunDto
                        {
                            RunId = "r-1",
                            ElsaInstanceId = "turn-1",
                            WorkflowId = PostgresKillHarness.SampleTurnFlowId,
                            WorkflowVersion = "sample-turn@1.0.0",
                            StageId = "ask_user",
                            StageLabel = "Ask",
                            WaitingFor = "human",
                            BookmarkToken = "bm-turn",
                        },
                    },
                },
            },
        };
        CatalogScriptRealKillTests.AssertActiveTreeHasNoExecutableSteps(cleanActiveTree, tracker);

        Action checkActive = () => CatalogScriptRealKillTests.AssertActiveTreeHasNoExecutableSteps(activeWithExecutableGrandchild, tracker);
        checkActive.Should().Throw<AssertionException>("a leaked executable grandchild in /active must fail");
        tracker.Count(PostgresKillHarness.SampleTurnFlowId, "work").Should().Be(1);

        var activeWithDuplicateChildId = new ActiveRunDto
        {
            RunId = "r-1",
            ElsaInstanceId = "main-1",
            WorkflowId = PostgresKillHarness.SampleMainFlowId,
            WorkflowVersion = "sample-main@1.0.0",
            StageId = "ask_part",
            StageLabel = "Ask",
            WaitingFor = "children",
            BookmarkToken = "bm-main",
            Children = new()
            {
                new ActiveRunDto
                {
                    RunId = "r-1",
                    ElsaInstanceId = "part-1",
                    WorkflowId = PostgresKillHarness.SamplePartFlowId,
                    WorkflowVersion = "sample-part@1.0.0",
                    StageId = "draft_turn",
                    StageLabel = "Draft",
                    WaitingFor = "children",
                    BookmarkToken = "bm-part",
                    Children = new()
                    {
                        new ActiveRunDto
                        {
                            RunId = "r-1",
                            ElsaInstanceId = "turn-1",
                            WorkflowId = PostgresKillHarness.SampleTurnFlowId,
                            WorkflowVersion = "sample-turn@1.0.0",
                            StageId = "ask_user",
                            StageLabel = "Ask",
                            WaitingFor = "human",
                            BookmarkToken = "bm-turn",
                        },
                        new ActiveRunDto
                        {
                            RunId = "r-1",
                            ElsaInstanceId = "turn-1",
                            WorkflowId = PostgresKillHarness.SampleTurnFlowId,
                            WorkflowVersion = "sample-turn@1.0.0",
                            StageId = "ask_user",
                            StageLabel = "Ask",
                            WaitingFor = "human",
                            BookmarkToken = "bm-turn-dup",
                        },
                    },
                },
            },
        };
        Action checkDuplicate = () => CatalogScriptRealKillTests.AssertActiveTreeHasNoExecutableSteps(activeWithDuplicateChildId, tracker);
        checkDuplicate.Should().Throw<AssertionException>("duplicate instance ids in /active must fail even when neither node is executable")
            .WithMessage("*duplicate instance id 'turn-1'*");

        var parentWithFinishedChildStillExecutable = new InternalCellDirectiveResponse
        {
            ElsaInstanceId = "part-1",
            BookmarkToken = "bm-part",
            WorkflowVersion = "sample-part@1.0.0",
            PackVersion = "tamma-elsa@test",
            Decision = new InternalCellDecision.SpawnSubWorkflows(new SpawnSubWorkflowsBody
            {
                StageId = "draft_turn",
                AwaitAll = true,
                Children = new()
                {
                    new InternalChildSpawn
                    {
                        ElsaInstanceId = "turn-1",
                        BookmarkToken = "bm-turn-2",
                        WorkflowId = PostgresKillHarness.SampleTurnFlowId,
                        Role = BrainRole.Orchestrator,
                        Step = leakedStep,
                    },
                },
                ChildStates = new()
                {
                    new ChildStateDto { ChildRunId = "turn-1", State = ChildRunState.Running },
                },
            }),
        };

        Action checkFinished = () => CatalogScriptRealKillTests.ExpectWaitingForFinishedChild(
            parentWithFinishedChildStillExecutable, "draft_turn", "bm-part", "turn-1", tracker);
        checkFinished.Should().Throw<AssertionException>("a finished child handed out as executable must fail");
    }

    [Test]
    public async Task ExtractCatalogFlowState_reads_only_Variables_state_and_rejects_decoys_or_missing_entries()
    {
        await using var sp = await BuildInMemoryCellAsync();
        var client = new InProcessBridgeClient(sp);
        var caller = new InternalCaller
        {
            TenantId = "7d1f6a52-3a51-4a5e-9a52-0b8d1d1a7c01",
            SeatId = "seat-local-state",
            SeatTier = SeatTier.Pro,
            Pool = CellPool.Desktop,
        };
        var runId = $"local-state-{Guid.NewGuid():N}";
        var atPrepare = await MustOk(client.StartAsync(new InternalCellStartRequest
        {
            RunId = runId,
            Caller = caller,
            WorkflowId = PostgresKillHarness.SampleMainFlowId,
            Issue = new IssueContext { Title = "State reader check", Summary = string.Empty, Labels = new(), Language = "csharp" },
            ProtocolVersion = "v3",
            RunContext = new RunContext { DeviceId = "dev-rk-1", ThreadId = "t-local-state", ProjectId = "proj-rk-1", Origin = RunOrigin.Chat },
            Capabilities = new() { BrainCellCapabilities.FullV3 },
        }));

        using var scope = sp.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<Elsa.Workflows.Management.IWorkflowInstanceStore>();
        var serializer = scope.ServiceProvider.GetRequiredService<Elsa.Workflows.IWorkflowStateSerializer>();
        var inst = (await store.FindManyAsync(new Elsa.Workflows.Management.Filters.WorkflowInstanceFilter { Id = atPrepare.ElsaInstanceId })).Single();
        var stateJson = serializer.Serialize(inst.WorkflowState);

        // 1. Real Elsa-serialized WorkflowState reads cleanly from root activityExecutionContext.properties["Variables"]["state"].
        CatalogFlowState realExtracted;
        using (var doc = System.Text.Json.JsonDocument.Parse(stateJson))
        {
            realExtracted = PostgresKillHarness.ExtractCatalogFlowState(doc.RootElement);
            realExtracted.WorkflowId.Should().Be(PostgresKillHarness.SampleMainFlowId);
            realExtracted.CurrentStageId.Should().Be("prepare");
        }

        var varsKey = Elsa.Workflows.WorkflowInstanceStorageDriver.VariablesDictionaryStateKey;
        var decoy = realExtracted with
        {
            Steps = 99,
            Results = new Dictionary<string, string>(StringComparer.Ordinal) { ["ask_part"] = "answered" },
        };
        var decoyJson = CatalogFlowPolicy.Serialize(decoy);

        static System.Text.Json.Nodes.JsonArray GetAecsArray(System.Text.Json.Nodes.JsonObject rootNode)
            => rootNode["activityExecutionContexts"] is System.Text.Json.Nodes.JsonArray arr
                ? arr
                : rootNode["activityExecutionContexts"]!["$values"]!.AsArray();

        static System.Text.Json.Nodes.JsonObject FindRootCtx(System.Text.Json.Nodes.JsonObject rootNode)
            => GetAecsArray(rootNode)
                .Select(n => n!.AsObject())
                .Single(c => !c.TryGetPropertyValue("parentContextId", out var p) || p is null);

        // 2. When the literal "state" key is missing, a suffix key like "other-scope:state" must NOT be accepted.
        var missingLiteralNode = System.Text.Json.Nodes.JsonNode.Parse(stateJson)!.AsObject();
        var missingLiteralVars = FindRootCtx(missingLiteralNode)["properties"]!.AsObject()[varsKey]!.AsObject();
        missingLiteralVars.Remove("state");
        missingLiteralVars["other-scope:state"] = decoyJson;
        using (var missingLiteralDoc = System.Text.Json.JsonDocument.Parse(missingLiteralNode.ToJsonString()))
        {
            Action readMissingLiteral = () => PostgresKillHarness.ExtractCatalogFlowState(missingLiteralDoc.RootElement);
            readMissingLiteral.Should().Throw<InvalidOperationException>().WithMessage("*not found*");
        }

        // A "state" nested under a variable called "value" or "_value" is not the literal entry either.
        foreach (var wrapperName in new[] { "value", "_value" })
        {
            var nestedNode = System.Text.Json.Nodes.JsonNode.Parse(stateJson)!.AsObject();
            var nestedVars = FindRootCtx(nestedNode)["properties"]!.AsObject()[varsKey]!.AsObject();
            nestedVars[wrapperName] = new System.Text.Json.Nodes.JsonObject { ["state"] = decoyJson };
            using (var nestedDoc = System.Text.Json.JsonDocument.Parse(nestedNode.ToJsonString()))
                PostgresKillHarness.ExtractCatalogFlowState(nestedDoc.RootElement).Steps
                    .Should().Be(realExtracted.Steps, $"a nested '{wrapperName}' entry must not replace the literal state entry");

            nestedVars.Remove("state");
            using var onlyNestedDoc = System.Text.Json.JsonDocument.Parse(nestedNode.ToJsonString());
            Action readOnlyNested = () => PostgresKillHarness.ExtractCatalogFlowState(onlyNestedDoc.RootElement);
            readOnlyNested.Should().Throw<InvalidOperationException>().WithMessage("*not found*");
        }

        // 3. Decoys outside the root context's literal Variables["state"] entry (in root properties, in a child context,
        // under another variable key, or under a scoped suffix key) must all be ignored.
        var node = System.Text.Json.Nodes.JsonNode.Parse(stateJson)!.AsObject();
        node["properties"]!.AsObject()["decoy_state_copy"] = decoyJson;
        var childCtx = GetAecsArray(node).Select(n => n!.AsObject()).First(c => c["parentContextId"] is not null);
        childCtx["properties"]!.AsObject()[varsKey] = new System.Text.Json.Nodes.JsonObject { ["state"] = decoyJson };
        FindRootCtx(node)["properties"]!.AsObject()[varsKey]!.AsObject()["decoy_state"] = decoyJson;
        FindRootCtx(node)["properties"]!.AsObject()[varsKey]!.AsObject()["other-scope:state"] = decoyJson;
        using (var decoyDoc = System.Text.Json.JsonDocument.Parse(node.ToJsonString()))
        {
            var extracted = PostgresKillHarness.ExtractCatalogFlowState(decoyDoc.RootElement);
            extracted.Steps.Should().Be(realExtracted.Steps, "decoys outside root Variables['state'] must be ignored");
            extracted.Results.Should().BeNull();
        }

        // 4. Duplicate literal "state" entries in root Variables must throw as ambiguous.
        var duplicateLiteralJson = $$"""
            {
              "activityExecutionContexts": [
                {
                  "id": "root-ctx",
                  "parentContextId": null,
                  "properties": {
                    "{{varsKey}}": {
                      "state": {{System.Text.Json.JsonSerializer.Serialize(CatalogFlowPolicy.Serialize(realExtracted))}},
                      "state": {{System.Text.Json.JsonSerializer.Serialize(decoyJson)}},
                      "value": { "state": {{System.Text.Json.JsonSerializer.Serialize(decoyJson)}} }
                    }
                  }
                }
              ]
            }
            """;
        using (var dupDoc = System.Text.Json.JsonDocument.Parse(duplicateLiteralJson))
        {
            Action readDup = () => PostgresKillHarness.ExtractCatalogFlowState(dupDoc.RootElement);
            readDup.Should().Throw<InvalidOperationException>().WithMessage("*ambiguous*");
        }

        // 5. Removing Variables from the root context must throw a clear failure rather than falling back to any decoy.
        FindRootCtx(node)["properties"]!.AsObject().Remove(varsKey);
        using (var missingDoc = System.Text.Json.JsonDocument.Parse(node.ToJsonString()))
        {
            Action readMissing = () => PostgresKillHarness.ExtractCatalogFlowState(missingDoc.RootElement);
            readMissing.Should().Throw<InvalidOperationException>().WithMessage($"*{varsKey}*");
        }
    }

    [Test]
    public void ValidateRequiredSchemaColumns_accepts_expected_types_and_rejects_wrong_type_or_missing_column()
    {
        var valid = PostgresKillHarness.RequiredSchemaColumns
            .ToDictionary(c => (c.Table, c.Column), c => c.AllowedDataTypes[0]);
        PostgresKillHarness.ValidateRequiredSchemaColumns(valid);

        var wrongBookmarkType = new Dictionary<(string Table, string Column), string>(valid)
        {
            [("tamma_brain_run_claims", "claimed_bookmark_id")] = "integer",
        };
        Action checkWrongType = () => PostgresKillHarness.ValidateRequiredSchemaColumns(wrongBookmarkType);
        checkWrongType.Should().Throw<InvalidOperationException>()
            .WithMessage("Harness compatibility check failed — harness does not fit this engine version:*claimed_bookmark_id*");

        var missingColumn = new Dictionary<(string Table, string Column), string>(valid);
        missingColumn.Remove(("tamma_brain_run_claims", "claimed_bookmark_id"));
        Action checkMissing = () => PostgresKillHarness.ValidateRequiredSchemaColumns(missingColumn);
        checkMissing.Should().Throw<InvalidOperationException>()
            .WithMessage("Harness compatibility check failed — harness does not fit this engine version:*claimed_bookmark_id*");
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

    [Test]
    public async Task LocalSignedFlowRelay_verifies_hmac_and_serves_signed_flow_lists()
    {
        var key1 = new Org.BouncyCastle.Crypto.Parameters.Ed25519PrivateKeyParameters(new Org.BouncyCastle.Security.SecureRandom());
        var key2 = new Org.BouncyCastle.Crypto.Parameters.Ed25519PrivateKeyParameters(new Org.BouncyCastle.Security.SecureRandom());
        await using var relay = await LocalSignedFlowRelay.StartAsync(key1);
        var files = PostgresKillHarness.BuildAllTestFlows();
        relay.PublishList(2, files, new HashSet<string>(StringComparer.Ordinal)
        {
            PostgresKillHarness.SampleTaskFlowId,
            PostgresKillHarness.SampleTaskInnerFlowId,
        });

        using var rawHttp = new HttpClient();
        using var unsignedResp = await rawHttp.GetAsync($"{relay.RelayUrl}/production/index.json");
        unsignedResp.StatusCode.Should().Be(System.Net.HttpStatusCode.Unauthorized);

        using var store = new RelayBrainFlowObjectStore(new BrainFlowStoreOptions
        {
            RelayUrl = new Uri(relay.RelayUrl),
            RelayKeyId = relay.RelayKeyId,
            RelayKey = relay.RelayKey,
        });
        var indexBytes = await store.GetAsync("production/index.json", 1024 * 1024, default);
        indexBytes.Should().NotBeNull();

        var opened = BrainFlowIndex.Open(
            indexBytes!,
            BrainFlowStoreOptions.DefaultChannel,
            new Dictionary<string, string>(StringComparer.Ordinal) { [BrainFlowStoreOptions.TestKeyId] = relay.PublicKeyBase64Url });
        opened.Seq.Should().Be(2);
        opened.Disabled.Should().BeEquivalentTo(new[]
        {
            PostgresKillHarness.SampleTaskFlowId,
            PostgresKillHarness.SampleTaskInnerFlowId,
        });

        var wrongPub = RealCellServerProcess.EncodeBase64Url(key2.GeneratePublicKey().GetEncoded());
        FluentActions.Invoking(() => BrainFlowIndex.Open(
                indexBytes!,
                BrainFlowStoreOptions.DefaultChannel,
                new Dictionary<string, string>(StringComparer.Ordinal) { [BrainFlowStoreOptions.TestKeyId] = wrongPub }))
            .Should().Throw<BrainFlowRefusedException>()
            .Which.Reason.Should().Be(BrainFlowReasons.BadSignature);

        // Verify the flow list carrying both sample-task-inner@1.0.0 and @1.1.0 passes subflow checks.
        var listWithV110 = PostgresKillHarness.BuildFlowListWithInnerV110(files);
        var (usableV110, refusedV110) = BrainFlowSubflows.Check(listWithV110, CellPool.Desktop);
        refusedV110.SelectMany(r => r.Problems.Select(p => $"{r.File.Key}: {p.Rule}: {p.Detail}")).Should().BeEmpty();
        usableV110.Where(f => f.FlowId == PostgresKillHarness.SampleTaskInnerFlowId)
            .Select(f => f.Version.ToString())
            .Should().BeEquivalentTo(new[] { "1.0.0", "1.1.0" });

        // Verify a held index.json request that exceeds the client deadline fails with a message naming the timeout.
        using var timedGate = relay.HoldNextIndexFetch();
        using var shortDeadlineStore = new RelayBrainFlowObjectStore(
            new BrainFlowStoreOptions
            {
                RelayUrl = new Uri(relay.RelayUrl),
                RelayKeyId = relay.RelayKeyId,
                RelayKey = relay.RelayKey,
            },
            deadline: TimeSpan.FromMilliseconds(200));
        await FluentActions.Awaiting(() => shortDeadlineStore.GetAsync("production/index.json", 1024 * 1024, default))
            .Should().ThrowAsync<BrainFlowRefusedException>();
        await timedGate.WaitForServerFetchAsync(TimeSpan.FromSeconds(5));
        (await FluentActions.Awaiting(() => timedGate.ReleaseAndWaitServedAsync(TimeSpan.FromSeconds(5)))
            .Should().ThrowAsync<TimeoutException>())
            .Which.Message.Should().Contain("45s").And.Contain("index.json");
    }
}
