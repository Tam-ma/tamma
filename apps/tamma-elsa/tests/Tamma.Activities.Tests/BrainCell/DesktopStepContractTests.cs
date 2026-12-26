using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Runtime;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Behaviour contract tests for the built-in desktop flows against the shared step contract
/// (<c>Fixtures/contract/server-steps.v1.json</c>). Drives the real Elsa workflows through
/// <see cref="ElsaBrainCellBridgeService"/> with the capabilities declared in the contract file.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class DesktopStepContractTests
{
    private const string PinnedSha256 = "f41a595fc142e058ccdbf52ce6cb80b5372793adb2387bbbf45d03332daa7886";
    private const string Tenant = "tenant-contract";
    private const string Seat = "seat-contract";

    /// <summary>
    /// Capabilities declared for each built-in flow when driving the bridge.
    /// Must match the <c>capabilities</c> list in <c>server-steps.v1.json</c>.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> DeclaredCapabilitiesByFlow =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            [DesktopRequirementsPolicy.WorkflowId] = new[]
            {
                "optional_max_turns", "reads_stages",
            },
            [DesktopTriagePolicy.WorkflowId] = new[]
            {
                "file_issue", "optional_max_turns", "reads_stages", "for_each", "calls_and_fill", "seats", "stage_prompts",
            },
            [DesktopCyclePolicy.RootWorkflowId] = new[]
            {
                "file_issue", "optional_max_turns", "reads_stages", "for_each", "calls_and_fill", "seats", "stage_prompts", "settle_choices",
            },
            [DesktopCyclePolicy.ChildWorkflowId] = new[]
            {
                "file_issue", "optional_max_turns", "reads_stages", "for_each", "calls_and_fill", "seats", "stage_prompts", "settle_choices",
            },
            [DesktopCodingPolicy.WorkflowId] = new[]
            {
                "file_issue", "optional_max_turns", "reads_stages", "settle_choices",
            },
            [DesktopDebugPolicy.WorkflowId] = new[]
            {
                "file_issue", "optional_max_turns", "reads_stages", "settle_choices",
            },
        };

    /// <summary>Execute stages not covered by this contract yet.</summary>
    private static readonly HashSet<string> StagesNotCoveredYet = new(StringComparer.Ordinal)
    {
        DesktopReviewSettle.TeamStage,
        DesktopReviewSettle.OrchestratorStage,
    };

    /// <summary>
    /// Questions present in the shared contract for another engine version that this engine version
    /// does not ask. Kept explicit so no stale contract entry goes unnoticed.
    /// </summary>
    private static readonly HashSet<(string Flow, ContractQuestion Question)> QuestionsNotAskedByThisEngineVersion = new()
    {
        (DesktopDebugPolicy.WorkflowId, ContractQuestion.Create(
            DesktopReviewSettle.OrchestratorStage, "escalation", DesktopReviewSettle.ReasonPerson, new[] { "accept", "revise", "escalate" })),
        (DesktopDebugPolicy.WorkflowId, ContractQuestion.Create(
            DesktopReviewSettle.OrchestratorStage, "escalation", DesktopReviewSettle.ReasonPerson, new[] { "accept", "escalate" })),
    };

    private static readonly HashSet<string> ReceiptContainers = new(StringComparer.Ordinal)
    {
        "coding", "debug", "triage", "requirements",
    };

    private static readonly string FilePath = Path.Combine(
        AppContext.BaseDirectory, "BrainCell", "Fixtures", "contract", "server-steps.v1.json");

    private ServiceProvider _provider = null!;
    private int _runSeq;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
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
            CellId = "desktop-cell-contract",
            Key = new byte[32],
            PackVersion = "tamma-elsa@9.9.9",
        });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        _provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(_provider);
        await SampleFlowCell.SeedAsync(_provider);
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown() => await _provider.DisposeAsync();

    // ── Contract model ──────────────────────────────────────────────────

    private sealed record ContractFlow(
        string Flow,
        IReadOnlyList<string> Capabilities,
        IReadOnlyList<ContractStep> Steps,
        IReadOnlyList<ContractChild> Children,
        IReadOnlyList<ContractQuestion>? Questions);

    private sealed record ContractStep(
        string Stage,
        string Protocol,
        string Role,
        JsonArray Calls,
        IReadOnlyList<string>? ReadsStages,
        JsonObject Report,
        IReadOnlyList<string> Needs);

    private sealed record ContractChild(string Stage, string Flow, string BeginsAt);

    private sealed record ContractQuestion(string Stage, string Kind, string ReasonCode, string ChoicesCsv)
    {
        public static ContractQuestion Create(string stage, string kind, string reasonCode, IEnumerable<string> choices)
            => new(stage, kind, reasonCode, string.Join(",", choices));

        public override string ToString() => $"{Stage} ({Kind}/{ReasonCode}: [{ChoicesCsv}])";
    }

    private static List<ContractFlow> LoadBuiltInFlows()
    {
        var root = JsonNode.Parse(File.ReadAllText(FilePath))!.AsObject();
        var flows = new List<ContractFlow>();
        foreach (var node in root["flows"]!.AsArray())
        {
            var o = node!.AsObject();
            var flowId = o["flow"]!.GetValue<string>();
            if (flowId == "research") continue;
            var caps = o["capabilities"]!.AsArray().Select(c => c!.GetValue<string>()).ToList();
            var steps = o["steps"]!.AsArray().Select(s =>
            {
                var so = s!.AsObject();
                return new ContractStep(
                    Stage: so["stage"]!.GetValue<string>(),
                    Protocol: so["protocol"]!.GetValue<string>(),
                    Role: so["role"]!.GetValue<string>(),
                    Calls: so["calls"]!.AsArray().DeepClone().AsArray(),
                    ReadsStages: so["reads_stages"] is JsonArray rs ? rs.Select(x => x!.GetValue<string>()).ToList() : null,
                    Report: so["report"]!.AsObject().DeepClone().AsObject(),
                    Needs: so["needs"]!.AsArray().Select(n => n!.GetValue<string>()).ToList());
            }).ToList();
            var children = o["children"] is JsonArray ca
                ? ca.Select(c =>
                {
                    var co = c!.AsObject();
                    return new ContractChild(
                        co["stage"]!.GetValue<string>(),
                        co["flow"]!.GetValue<string>(),
                        co["begins_at"]!.GetValue<string>());
                }).ToList()
                : new List<ContractChild>();
            List<ContractQuestion>? questions = null;
            if (o["questions"] is JsonArray qa)
            {
                questions = new List<ContractQuestion>();
                foreach (var qn in qa)
                {
                    var qo = qn!.AsObject();
                    var kind = qo["kind"]!.GetValue<string>();
                    var reason = qo["reason_code"]!.GetValue<string>();
                    var choices = qo["choices"]!.AsArray().Select(c => c!.GetValue<string>()).ToList();
                    foreach (var st in qo["stages"]!.AsArray().Select(s => s!.GetValue<string>()))
                        questions.Add(ContractQuestion.Create(st, kind, reason, choices));
                }
            }
            flows.Add(new ContractFlow(flowId, caps, steps, children, questions));
        }
        return flows;
    }

    private static ContractFlow FlowOf(string flowId)
        => LoadBuiltInFlows().Single(f => f.Flow == flowId);

    private static string Slug(string s)
        => new(s.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

    // ── Test case sources ───────────────────────────────────────────────

    private static IEnumerable<TestCaseData> StepShapeCases()
    {
        foreach (var flow in LoadBuiltInFlows())
        foreach (var step in flow.Steps)
        {
            yield return new TestCaseData(flow.Flow, step.Stage)
                .SetName($"Step_shape__{Slug(flow.Flow)}__{Slug(step.Stage)}");
        }
    }

    private static IEnumerable<TestCaseData> ReportAcceptedCases()
    {
        foreach (var flow in LoadBuiltInFlows())
        foreach (var step in flow.Steps)
        {
            yield return new TestCaseData(flow.Flow, step.Stage)
                .SetName($"Report_accepted__{Slug(flow.Flow)}__{Slug(step.Stage)}");
        }
    }

    private static IEnumerable<TestCaseData> NeedsCases()
    {
        foreach (var flow in LoadBuiltInFlows())
        foreach (var step in flow.Steps)
        foreach (var pointer in step.Needs)
        {
            yield return new TestCaseData(flow.Flow, step.Stage, pointer)
                .SetName($"Needs_required__{Slug(flow.Flow)}__{Slug(step.Stage)}__{Slug(pointer.TrimStart('/'))}");
        }
    }

    private static IEnumerable<TestCaseData> OptionalFieldCases()
    {
        foreach (var flow in LoadBuiltInFlows())
        foreach (var step in flow.Steps)
        {
            var needs = new HashSet<string>(step.Needs, StringComparer.Ordinal);
            foreach (var (key, value) in step.Report)
            {
                if (key is "status" or "documents") continue;
                var topPtr = "/" + key;
                if (ReceiptContainers.Contains(key) && value is JsonObject nested)
                {
                    foreach (var (nestedKey, _) in nested)
                    {
                        var ptr = $"/{key}/{nestedKey}";
                        if (!IsCoveredByNeeds(ptr, needs))
                        {
                            yield return new TestCaseData(flow.Flow, step.Stage, ptr)
                                .SetName($"Optional_field__{Slug(flow.Flow)}__{Slug(step.Stage)}__{Slug(ptr.TrimStart('/'))}");
                        }
                    }
                }
                else if (!IsCoveredByNeeds(topPtr, needs))
                {
                    yield return new TestCaseData(flow.Flow, step.Stage, topPtr)
                        .SetName($"Optional_field__{Slug(flow.Flow)}__{Slug(step.Stage)}__{Slug(topPtr.TrimStart('/'))}");
                }
            }
        }
    }

    private static IEnumerable<TestCaseData> FlowCoverageCases()
    {
        foreach (var flow in LoadBuiltInFlows())
        {
            yield return new TestCaseData(flow.Flow)
                .SetName($"Execute_stages_in_contract__{Slug(flow.Flow)}");
        }
    }

    private static IEnumerable<TestCaseData> CapabilityCases()
    {
        foreach (var flow in LoadBuiltInFlows())
        {
            yield return new TestCaseData(flow.Flow)
                .SetName($"Declared_capabilities__{Slug(flow.Flow)}");
        }
    }

    private static IEnumerable<TestCaseData> QuestionCoverageCases()
    {
        foreach (var flow in LoadBuiltInFlows())
        {
            yield return new TestCaseData(flow.Flow)
                .SetName($"Questions_match_contract__{Slug(flow.Flow)}");
        }
    }

    private static IEnumerable<TestCaseData> ChildSpawnCases()
    {
        foreach (var flow in LoadBuiltInFlows())
        foreach (var child in flow.Children)
        {
            yield return new TestCaseData(flow.Flow, child.Stage, child.Flow, child.BeginsAt)
                .SetName($"Child_spawn__{Slug(flow.Flow)}__{Slug(child.Stage)}__{Slug(child.Flow)}");
        }
    }

    private static bool IsCoveredByNeeds(string pointer, HashSet<string> needs)
        => needs.Contains(pointer) || needs.Any(n => n.StartsWith(pointer + "/", StringComparison.Ordinal));

    // ── Tests ───────────────────────────────────────────────────────────

    [Test]
    public void The_file_is_the_pinned_copy()
        => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(FilePath))).ToLowerInvariant()
            .Should().Be(PinnedSha256);

    [TestCaseSource(nameof(CapabilityCases))]
    public void Declared_capabilities_match_contract(string flowId)
    {
        var flow = FlowOf(flowId);
        DeclaredCapabilitiesByFlow.Should().ContainKey(flowId, $"flow '{flowId}' must declare its capabilities in the test");
        flow.Capabilities.Should().Equal(DeclaredCapabilitiesByFlow[flowId],
            $"capabilities in server-steps.v1.json for '{flowId}' must match the capabilities declared by the test");
    }

    [TestCaseSource(nameof(StepShapeCases))]
    public async Task Step_matches_contract(string flowId, string stageId)
    {
        var flow = FlowOf(flowId);
        var expected = flow.Steps.Single(s => s.Stage == stageId);
        var at = await ReachStageAsync(flow, stageId);
        var step = at.Decision.Should().BeOfType<InternalCellDecision.Execute>(
            $"{flowId}/{stageId} should hand out an execute step").Subject.Step;

        step.StageId.Should().Be(expected.Stage);
        step.Role.ToWire().Should().Be(expected.Role, $"{flowId}/{stageId} role");

        if (expected.ReadsStages is null)
            (step.ReadsStages ?? Array.Empty<string>()).Should().BeEmpty($"{flowId}/{stageId} reads_stages");
        else
            step.ReadsStages.Should().Equal(expected.ReadsStages, $"{flowId}/{stageId} reads_stages");

        var actualCalls = JsonNode.Parse(BrainCellWire.Serialize(step.ExactCalls))!.AsArray();
        actualCalls.Count.Should().Be(expected.Calls.Count,
            $"{flowId}/{stageId} exact_calls count: actual={actualCalls.ToJsonString()}, expected={expected.Calls.ToJsonString()}");

        for (var i = 0; i < expected.Calls.Count; i++)
            AssertCallMatches(flowId, stageId, i, actualCalls[i]!.AsObject(), expected.Calls[i]!.AsObject());
    }

    [TestCaseSource(nameof(ReportAcceptedCases))]
    public async Task Report_is_accepted_and_moves_on(string flowId, string stageId)
    {
        var flow = FlowOf(flowId);
        var expected = flow.Steps.Single(s => s.Stage == stageId);
        var at = await ReachStageAsync(flow, stageId);

        var receipt = ParseReceipt(expected.Report);
        var result = await SubmitReceiptAsync(at, stageId, receipt);
        result.Ok.Should().BeTrue(
            $"{flowId}/{stageId} rejected contract report: {result.StatusCode} {result.Error}");

        AssertMovedOn(flowId, stageId, result.Value!);
    }

    [TestCaseSource(nameof(NeedsCases))]
    public async Task Missing_needed_field_changes_outcome_or_does_not_count_as_done(string flowId, string stageId, string pointer)
    {
        var flow = FlowOf(flowId);
        var expected = flow.Steps.Single(s => s.Stage == stageId);

        // Baseline: where the full contract report leads.
        var baselineAt = await ReachStageAsync(flow, stageId);
        var baselineResult = await SubmitReceiptAsync(baselineAt, stageId, ParseReceipt(expected.Report));
        baselineResult.Ok.Should().BeTrue($"{flowId}/{stageId} baseline report should succeed");
        var baselineKey = OutcomeSignature(flowId, baselineResult.Value!);

        var at = await ReachStageAsync(flow, stageId);
        var mutated = expected.Report.DeepClone().AsObject();
        RemoveJsonPointer(mutated, pointer).Should().BeTrue(
            $"pointer '{pointer}' must exist in contract report for {flowId}/{stageId}");

        StepReceipt receipt;
        try
        {
            receipt = ParseReceipt(mutated);
        }
        catch (JsonException)
        {
            // Removing the field makes the receipt unreadable as wire JSON.
            return;
        }

        var result = await SubmitReceiptAsync(at, stageId, receipt);
        if (!result.Ok)
            return;

        AssertDidNotTakeNormalPath(flowId, stageId, pointer, baselineKey, result.Value!);
    }

    [TestCaseSource(nameof(OptionalFieldCases))]
    public async Task Omitting_optional_field_still_moves_on(string flowId, string stageId, string pointer)
    {
        var flow = FlowOf(flowId);
        var expected = flow.Steps.Single(s => s.Stage == stageId);
        var at = await ReachStageAsync(flow, stageId);

        var mutated = expected.Report.DeepClone().AsObject();
        RemoveJsonPointer(mutated, pointer).Should().BeTrue(
            $"pointer '{pointer}' must exist in contract report for {flowId}/{stageId}");

        var receipt = ParseReceipt(mutated);
        var result = await SubmitReceiptAsync(at, stageId, receipt);
        result.Ok.Should().BeTrue(
            $"{flowId}/{stageId} without optional '{pointer}' was refused: {result.StatusCode} {result.Error}");

        AssertMovedOn(flowId, stageId, result.Value!, context: $"without optional '{pointer}'");
    }

    [TestCaseSource(nameof(FlowCoverageCases))]
    public void Every_engine_execute_stage_is_in_contract(string flowId)
    {
        var flow = FlowOf(flowId);
        var contractStages = flow.Steps.Select(s => s.Stage).ToHashSet(StringComparer.Ordinal);
        var capabilities = DeclaredCapabilitiesByFlow[flowId];
        var engineStages = DiscoverEngineExecuteStages(flowId, capabilities);

        var missing = engineStages
            .Where(s => !StagesNotCoveredYet.Contains(s))
            .Where(s => !contractStages.Contains(s))
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();

        missing.Should().BeEmpty(
            $"engine execute stages for '{flowId}' with capabilities [{string.Join(", ", capabilities)}] must appear in server-steps.v1.json");
    }

    [TestCaseSource(nameof(QuestionCoverageCases))]
    public void Questions_match_contract(string flowId)
    {
        var flow = FlowOf(flowId);
        flow.Questions.Should().NotBeNull(
            $"'{flowId}' must include a questions array in server-steps.v1.json (empty array when the flow asks no questions)");
        var contractQuestions = flow.Questions!.ToHashSet();
        var capabilities = DeclaredCapabilitiesByFlow[flowId];
        var engineQuestions = DiscoverEngineQuestions(flowId, capabilities);

        var missingFromContract = engineQuestions
            .Where(q => !contractQuestions.Contains(q))
            .OrderBy(q => q.ToString(), StringComparer.Ordinal)
            .ToList();
        missingFromContract.Should().BeEmpty(
            $"every question the engine asks for '{flowId}' must appear in server-steps.v1.json");

        var notAskedByThisEngine = contractQuestions
            .Where(q => !engineQuestions.Contains(q))
            .Where(q => !QuestionsNotAskedByThisEngineVersion.Contains((flowId, q)))
            .OrderBy(q => q.ToString(), StringComparer.Ordinal)
            .ToList();
        notAskedByThisEngine.Should().BeEmpty(
            $"contract questions for '{flowId}' not asked by this engine version must be listed in QuestionsNotAskedByThisEngineVersion");

        var staleAllowlist = QuestionsNotAskedByThisEngineVersion
            .Where(x => x.Flow == flowId && (!contractQuestions.Contains(x.Question) || engineQuestions.Contains(x.Question)))
            .Select(x => x.Question.ToString())
            .ToList();
        staleAllowlist.Should().BeEmpty(
            $"QuestionsNotAskedByThisEngineVersion for '{flowId}' should contain only contract entries not asked by this engine version");
    }

    [TestCaseSource(nameof(ChildSpawnCases))]
    public async Task Cycle_spawns_contracted_child_flow_at_expected_stage(
        string parentFlowId, string parentStage, string childFlowId, string beginsAt)
    {
        parentFlowId.Should().Be(DesktopCyclePolicy.RootWorkflowId);
        var flow = FlowOf(parentFlowId);
        var labels = childFlowId == DesktopCodingPolicy.WorkflowId
            ? new List<string> { "tamma:feature" }
            : new List<string> { "tamma:chore", "fanout" };

        var r = await StartAsync(parentFlowId, labels: labels);
        r = await NextOkAsync(r, DesktopCyclePolicy.Plan, ReportFor(flow, DesktopCyclePolicy.Plan));
        var spawned = r.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>(
            $"{parentFlowId}/{parentStage} should spawn {childFlowId}").Subject.Body;

        spawned.StageId.Should().Be(parentStage);
        spawned.Children.Should().NotBeEmpty();
        spawned.Children.Should().OnlyContain(c => c.WorkflowId == childFlowId && c.Step.StageId == beginsAt);
    }

    // ── Assertions ──────────────────────────────────────────────────────

    private static void AssertCallMatches(string flowId, string stageId, int index, JsonObject actual, JsonObject expected)
    {
        var ctx = $"{flowId}/{stageId} call[{index}]";
        var actualType = actual["type"]?.GetValue<string>();
        var expectedType = expected["type"]?.GetValue<string>();
        actualType.Should().Be(expectedType, $"{ctx} type");

        switch (expectedType)
        {
            case "file_issue":
                actual["kind"]?.GetValue<string>().Should().Be(expected["kind"]?.GetValue<string>(), $"{ctx} kind");
                actual["when"]?.GetValue<string>().Should().Be(expected["when"]?.GetValue<string>(), $"{ctx} when");
                actual.Select(p => p.Key).Should().BeEquivalentTo(expected.Select(p => p.Key), $"{ctx} field names");
                actual["code_comment"]!.AsObject().Select(p => p.Key)
                    .Should().BeEquivalentTo(expected["code_comment"]!.AsObject().Select(p => p.Key), $"{ctx} code_comment field names");
                break;

            case "provider_turn":
                actual.Select(p => p.Key).Should().BeEquivalentTo(expected.Select(p => p.Key), $"{ctx} field names");
                actual["role"]?.GetValue<string>().Should().Be(expected["role"]?.GetValue<string>(), $"{ctx} role");
                actual["tier"]?.GetValue<string>().Should().Be(expected["tier"]?.GetValue<string>(), $"{ctx} tier");
                actual["allowed_tools"]!.AsArray().Select(x => x!.GetValue<string>())
                    .Should().Equal(expected["allowed_tools"]!.AsArray().Select(x => x!.GetValue<string>()), $"{ctx} allowed_tools");
                break;

            case "verify_gate":
                actual.Select(p => p.Key).Should().BeEquivalentTo(expected.Select(p => p.Key), $"{ctx} field names");
                actual["gate_id"]?.GetValue<string>().Should().Be(expected["gate_id"]?.GetValue<string>(), $"{ctx} gate_id");
                actual["required_checks"]!.AsArray().Select(x => x!.GetValue<string>())
                    .Should().Equal(expected["required_checks"]!.AsArray().Select(x => x!.GetValue<string>()), $"{ctx} required_checks");
                break;

            case "git_action":
                actual.Select(p => p.Key).Should().BeEquivalentTo(expected.Select(p => p.Key), $"{ctx} field names");
                actual["action_key"]?.GetValue<string>().Should().Be(expected["action_key"]?.GetValue<string>(), $"{ctx} action_key");
                break;

            default:
                JsonNode.DeepEquals(actual, expected).Should().BeTrue(
                    $"{ctx}: actual={actual.ToJsonString()}, expected={expected.ToJsonString()}");
                break;
        }
    }

    private static void AssertMovedOn(string flowId, string stageId, InternalCellDirectiveResponse response, string? context = null)
    {
        var label = context is null ? $"{flowId}/{stageId}" : $"{flowId}/{stageId} ({context})";
        switch (response.Decision)
        {
            case InternalCellDecision.Complete:
                return;

            case InternalCellDecision.Execute next:
                next.Step.StageId.Should().NotBe(stageId, $"{label} should move on from '{stageId}'");
                IsSentBackStage(flowId, stageId, next.Step.StageId).Should().BeFalse(
                    $"{label} was sent back to '{next.Step.StageId}' instead of moving on");
                if (flowId == DesktopTriagePolicy.WorkflowId && stageId == DesktopTriagePolicy.CreateChildren
                    && next.Step.StageId == DesktopTriagePolicy.WriteLabels)
                {
                    next.Step.Brief.Should().NotContain("tamma:error",
                        $"{label} fell back to error labels instead of moving on cleanly");
                }
                return;

            case InternalCellDecision.AwaitHuman wait:
                IsNormalHumanWait(flowId, stageId, wait.Wait).Should().BeTrue(
                    $"{label} paused on unexpected wait kind={wait.Wait.Kind} reason={wait.Wait.ReasonCode}");
                return;

            case InternalCellDecision.SpawnSubWorkflows:
                return;

            default:
                Assert.Fail($"{label} ended in unexpected decision: {response.Decision.GetType().Name}");
                break;
        }
    }

    private static string OutcomeSignature(string flowId, InternalCellDirectiveResponse response) => response.Decision switch
    {
        InternalCellDecision.Complete => "complete",
        InternalCellDecision.SpawnSubWorkflows s => $"spawn:{s.Body.StageId}",
        InternalCellDecision.AwaitHuman w => $"await:{w.Wait.StageId}:{w.Wait.Kind}:{w.Wait.ReasonCode}",
        InternalCellDecision.Execute e when flowId == DesktopTriagePolicy.WorkflowId && e.Step.StageId == DesktopTriagePolicy.WriteLabels
            => $"execute:{e.Step.StageId}:{(e.Step.Brief.Contains("tamma:error", StringComparison.Ordinal) ? "error" : "ok")}",
        InternalCellDecision.Execute e => $"execute:{e.Step.StageId}",
        var d => d.GetType().Name,
    };

    private static void AssertDidNotTakeNormalPath(
        string flowId, string stageId, string pointer, string baselineKey, InternalCellDirectiveResponse response)
    {
        var label = $"{flowId}/{stageId} without '{pointer}'";
        var actualKey = OutcomeSignature(flowId, response);

        if (response.Decision is InternalCellDecision.Execute next)
        {
            if (next.Step.StageId == stageId || IsSentBackStage(flowId, stageId, next.Step.StageId))
                return;
        }
        if (response.Decision is InternalCellDecision.AwaitHuman wait && wait.Wait.Kind == HumanWaitKind.Escalation)
            return;

        actualKey.Should().NotBe(baselineKey,
            $"{label} took the same transition ({baselineKey}) as the complete report");
    }

    private static bool IsNormalHumanWait(string flowId, string stageId, InternalAwaitHuman wait)
        => (flowId, stageId, wait.Kind) switch
        {
            (DesktopRequirementsPolicy.WorkflowId, DesktopRequirementsPolicy.Ask, HumanWaitKind.Question) => true,
            (DesktopRequirementsPolicy.WorkflowId, DesktopRequirementsPolicy.Write, HumanWaitKind.PlanDecision) => true,
            (DesktopTriagePolicy.WorkflowId, DesktopTriagePolicy.Ask, HumanWaitKind.Question) => true,
            _ => false,
        };

    private static bool IsSentBackStage(string flowId, string fromStage, string toStage)
        => (flowId, fromStage, toStage) switch
        {
            (DesktopCyclePolicy.RootWorkflowId, DesktopCyclePolicy.Verify, DesktopCyclePolicy.Repair) => true,
            (DesktopCyclePolicy.RootWorkflowId, DesktopCyclePolicy.Review, DesktopCyclePolicy.Implement) => true,
            (DesktopCyclePolicy.ChildWorkflowId, DesktopCyclePolicy.Verify, DesktopCyclePolicy.Repair) => true,
            (DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.RedReview, DesktopCodingPolicy.Green) => true,
            (DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Verify, DesktopCodingPolicy.Green) => true,
            (DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.SelfReview, DesktopCodingPolicy.Green) => true,
            (DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.RootCauseReview, DesktopDebugPolicy.Hypothesize) => true,
            (DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Verify, DesktopDebugPolicy.Fix) => true,
            (DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Review, DesktopDebugPolicy.Fix) => true,
            _ => false,
        };

    // ── Engine stage discovery (reads directly from policy code) ────────

    private static HashSet<string> DiscoverEngineExecuteStages(string flowId, IReadOnlyList<string> capabilities)
    {
        var hasFileIssue = BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.FileIssue);
        var hasAcceptance = BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.Acceptance);
        var hasRefusalDispute = BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.RefusalDispute);
        var issueJson = BrainCellWire.Serialize(new IssueContext { Title = "Contract stage probe" });
        var dummyFiling = SampleFiling();
        var dummyTeamSettle = DesktopReviewSettle.Begin(1, "review", DesktopReviewSettle.Team, null, 1, 0, null);
        var dummyOrcSettle = DesktopReviewSettle.Begin(1, "review", DesktopReviewSettle.Orchestrator, null, 1, 0, null);

        var stages = new HashSet<string>(StringComparer.Ordinal);
        switch (flowId)
        {
            case DesktopRequirementsPolicy.WorkflowId:
            {
                var init = DesktopRequirementsPolicy.Initial(protocolVersion: BrainCellProtocolVersion.V2);
                foreach (var c in PolicyStringConstants(typeof(DesktopRequirementsPolicy)))
                {
                    if (AcceptsStep(() => DesktopRequirementsPolicy.StepFor(init with { Stage = c }), c))
                        stages.Add(c);
                }
                break;
            }

            case DesktopTriagePolicy.WorkflowId:
            {
                var init = DesktopTriagePolicy.Initial(issueJson, BrainCellProtocolVersion.V2);
                var candidates = PolicyStringConstants(typeof(DesktopTriagePolicy)).ToHashSet(StringComparer.Ordinal);
                for (var i = 0; i < 16; i++)
                {
                    try { candidates.Add(DesktopTriagePolicy.ReviewStage(i, v3: false)); } catch (IndexOutOfRangeException) { break; }
                }
                foreach (var c in candidates)
                {
                    // Under protocol v2, split.review.*, split.decide, and decision.review.pentester are not reached (v3 only).
                    if (c.StartsWith("split.review.", StringComparison.Ordinal)
                        || c == DesktopTriagePolicy.SplitDecide
                        || c == DesktopTriagePolicy.PentesterReviewStage)
                        continue;
                    if (AcceptsTriageStep(init, c))
                        stages.Add(c);
                }
                break;
            }

            case DesktopCyclePolicy.RootWorkflowId:
            {
                var init = DesktopCyclePolicy.Initial(
                    issueJson, isChild: false, protocolVersion: BrainCellProtocolVersion.V2,
                    acceptanceSupported: hasAcceptance, fileIssueSupported: hasFileIssue);
                var candidates = PolicyStringConstants(typeof(DesktopCyclePolicy))
                    .Concat(SharedPolicyStages());
                foreach (var c in candidates)
                {
                    if (c == DesktopCyclePolicy.Accept && !hasAcceptance) continue;
                    if (c == DesktopCyclePolicy.FileIssue && !hasFileIssue) continue;
                    var state = init with
                    {
                        Stage = c,
                        Filing = c == DesktopCyclePolicy.FileIssue ? dummyFiling : null,
                        Settle = c == DesktopCyclePolicy.SettleOrchestrator ? dummyOrcSettle : null,
                    };
                    if (AcceptsStep(() => DesktopCyclePolicy.StepFor(state), c))
                        stages.Add(c);
                }
                break;
            }

            case DesktopCyclePolicy.ChildWorkflowId:
            {
                var init = DesktopCyclePolicy.Initial(
                    issueJson, isChild: true, protocolVersion: BrainCellProtocolVersion.V2,
                    acceptanceSupported: hasAcceptance, fileIssueSupported: hasFileIssue);
                var queue = new Queue<DesktopCycleState>();
                var visited = new HashSet<string>(StringComparer.Ordinal);
                queue.Enqueue(init);
                var outcomes = new[]
                {
                    WaitForDesktopStepActivity.OutcomeSucceeded,
                    WaitForDesktopStepActivity.OutcomeNeedsRevision,
                    WaitForDesktopStepActivity.OutcomeFailed,
                };
                while (queue.Count > 0)
                {
                    var cur = queue.Dequeue();
                    if (cur.IsTerminal || cur.PendingWait is not null || !visited.Add(cur.Stage)) continue;
                    if (AcceptsStep(() => DesktopCyclePolicy.StepFor(cur), cur.Stage))
                        stages.Add(cur.Stage);
                    foreach (var o in outcomes)
                    {
                        var next = DesktopCyclePolicy.Advance(cur, o, "{\"status\":\"succeeded\"}");
                        if (!next.IsTerminal && next.PendingWait is null && !visited.Contains(next.Stage))
                            queue.Enqueue(next);
                    }
                }
                break;
            }

            case DesktopCodingPolicy.WorkflowId:
            {
                var init = DesktopCodingPolicy.Initial(
                    issueJson, isChild: false, protocolVersion: BrainCellProtocolVersion.V2,
                    fileIssueSupported: hasFileIssue, refusalDisputeSupported: hasRefusalDispute);
                var candidates = PolicyStringConstants(typeof(DesktopCodingPolicy))
                    .Concat(SharedPolicyStages());
                foreach (var c in candidates)
                {
                    if (c == DesktopCodingPolicy.FileIssue && !hasFileIssue) continue;
                    if (c == DesktopCodingPolicy.VerifyRefusal && !hasRefusalDispute) continue;
                    var state = init with
                    {
                        Stage = c,
                        Filing = c == DesktopCodingPolicy.FileIssue ? dummyFiling : null,
                        Settle = c == DesktopCodingPolicy.Settle ? dummyTeamSettle
                            : c == DesktopCodingPolicy.SettleOrchestrator ? dummyOrcSettle
                            : null,
                    };
                    if (AcceptsStep(() => DesktopCodingPolicy.StepFor(state), c))
                        stages.Add(c);
                }
                break;
            }

            case DesktopDebugPolicy.WorkflowId:
            {
                var init = DesktopDebugPolicy.Initial(
                    protocolVersion: BrainCellProtocolVersion.V2, fileIssueSupported: hasFileIssue);
                var candidates = PolicyStringConstants(typeof(DesktopDebugPolicy))
                    .Concat(SharedPolicyStages());
                foreach (var c in candidates)
                {
                    if (c == DesktopDebugPolicy.FileIssue && !hasFileIssue) continue;
                    var state = init with
                    {
                        Stage = c,
                        Filing = c == DesktopDebugPolicy.FileIssue ? dummyFiling : null,
                        Settle = c == DesktopDebugPolicy.Settle ? dummyTeamSettle
                            : c == DesktopDebugPolicy.SettleOrchestrator ? dummyOrcSettle
                            : null,
                    };
                    if (AcceptsStep(() => DesktopDebugPolicy.StepFor(state), c))
                        stages.Add(c);
                }
                break;
            }

            default:
                throw new InvalidOperationException($"Unsupported built-in flow '{flowId}'.");
        }
        return stages;
    }

    // ── Engine question discovery (exercises policy transitions directly) ──

    private static HashSet<ContractQuestion> DiscoverEngineQuestions(string flowId, IReadOnlyList<string> capabilities)
    {
        var found = new HashSet<ContractQuestion>();
        void Record(string stage, PendingHumanWait? wait)
        {
            if (wait is null) return;
            found.Add(ContractQuestion.Create(stage, wait.Kind, wait.ReasonCode ?? string.Empty, wait.Options.Select(o => o.Id)));
        }

        var hasFileIssue = BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.FileIssue);
        var hasAcceptance = BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.Acceptance);
        var hasApprovalChanges = BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.ApprovalChanges);
        var hasRedTestsEdited = BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.RedTestsEdited);
        var issueJson = BrainCellWire.Serialize(new IssueContext { Title = "Question probe" });
        var stages = DiscoverEngineExecuteStages(flowId, capabilities);
        var filing = SampleFiling();

        switch (flowId)
        {
            case DesktopRequirementsPolicy.WorkflowId:
            {
                var init = DesktopRequirementsPolicy.Initial(protocolVersion: BrainCellProtocolVersion.V2);
                foreach (var st in stages)
                {
                    var s = init with { Stage = st };
                    Record(st, DesktopRequirementsPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeBlocked, null).PendingWait);
                    var atLimit = s with { Attempts = new Dictionary<string, int> { [st] = init.RetryLimit } };
                    Record(st, DesktopRequirementsPolicy.Advance(atLimit, WaitForDesktopStepActivity.OutcomeFailed, null).PendingWait);
                    var same = s with { AnsweredResultCode = $"{st}|step_failed" };
                    Record(st, DesktopRequirementsPolicy.Advance(same, WaitForDesktopStepActivity.OutcomeFailed, null).PendingWait);
                }
                var askReceipt = BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Requirements = new RequirementsReceipt
                    {
                        Questions = new() { new WaitQuestion { Text = "Which option?", Options = new() { "A", "B" } } },
                    },
                });
                var asked = DesktopRequirementsPolicy.Advance(init with { Stage = DesktopRequirementsPolicy.Ask }, WaitForDesktopStepActivity.OutcomeSucceeded, askReceipt);
                Record(asked.Stage, asked.PendingWait);

                var writeReceipt = BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Documents = new() { new DocumentSummary { Kind = DocumentKind.Other, Sha256 = new string('a', 64), ByteLen = 10 } },
                });
                var written = DesktopRequirementsPolicy.Advance(init with { Stage = DesktopRequirementsPolicy.Write }, WaitForDesktopStepActivity.OutcomeSucceeded, writeReceipt);
                Record(written.Stage, written.PendingWait);
                break;
            }

            case DesktopTriagePolicy.WorkflowId:
            {
                var init = DesktopTriagePolicy.Initial(issueJson, BrainCellProtocolVersion.V2);
                foreach (var st in stages)
                {
                    var s = init with { Stage = st };
                    var atLimit = s with { Attempts = new Dictionary<string, int> { [st] = init.RetryLimit } };
                    Record(st, DesktopTriagePolicy.Advance(atLimit, WaitForDesktopStepActivity.OutcomeFailed, null).PendingWait);
                    var same = s with { AnsweredResultCode = $"{st}|Failed" };
                    Record(st, DesktopTriagePolicy.Advance(same, WaitForDesktopStepActivity.OutcomeFailed, null).PendingWait);
                }
                var asked = DesktopTriagePolicy.Advance(init with { Stage = DesktopTriagePolicy.Ask }, WaitForDesktopStepActivity.OutcomeSucceeded, null);
                Record(asked.Stage, asked.PendingWait);
                break;
            }

            case DesktopCyclePolicy.RootWorkflowId:
            {
                var init = DesktopCyclePolicy.Initial(
                    issueJson, isChild: false, protocolVersion: BrainCellProtocolVersion.V2,
                    acceptanceSupported: hasAcceptance, fileIssueSupported: hasFileIssue, approvalChanges: hasApprovalChanges);
                var nonCodeIssue = BrainCellWire.Serialize(new IssueContext { Title = "Question probe chore", Labels = new() { "tamma:chore" } });
                var initNonCode = DesktopCyclePolicy.Initial(
                    nonCodeIssue, isChild: false, protocolVersion: BrainCellProtocolVersion.V2,
                    acceptanceSupported: hasAcceptance, fileIssueSupported: hasFileIssue, approvalChanges: hasApprovalChanges);
                var planApprovalIssue = BrainCellWire.Serialize(new IssueContext { Title = "Plan approval", Labels = new() { "plan-approval" } });
                var planWait = DesktopCyclePolicy.Advance(init with { IssueJson = planApprovalIssue, Stage = DesktopCyclePolicy.Plan }, WaitForDesktopStepActivity.OutcomeSucceeded, "{\"status\":\"succeeded\"}");
                Record(planWait.Stage, planWait.PendingWait);

                foreach (var baseState in new[] { init, initNonCode })
                foreach (var st in stages.Where(x => x is not (DesktopCyclePolicy.FileIssue or DesktopCyclePolicy.SettleOrchestrator)))
                {
                    var s = baseState with { Stage = st };
                    Record(st, DesktopCyclePolicy.Advance(s, WaitForDesktopStepActivity.OutcomeBlocked, null).PendingWait);
                    Record(st, DesktopCyclePolicy.Advance(s, WaitForDesktopStepActivity.OutcomeNeedsApproval, null).PendingWait);
                    Record(st, DesktopCyclePolicy.Advance(s, WaitForDesktopStepActivity.OutcomeDenied, null).PendingWait);

                    var budgetKey = st == DesktopCyclePolicy.Repair ? DesktopCyclePolicy.Verify : st;
                    var maxR = DesktopCyclePolicy.MaxRetriesFor(s, st);
                    var atLimit = s with { Replanned = true, Attempts = new Dictionary<string, int> { [budgetKey] = maxR } };
                    Record(st, DesktopCyclePolicy.Advance(atLimit, WaitForDesktopStepActivity.OutcomeNeedsRevision, "{\"status\":\"needs_revision\"}").PendingWait);
                    Record(st, DesktopCyclePolicy.Advance(atLimit, WaitForDesktopStepActivity.OutcomeFailed, "{\"status\":\"failed\"}").PendingWait);
                    var same = s with { AnsweredResultCode = $"{st}|step_failed" };
                    Record(st, DesktopCyclePolicy.Advance(same, WaitForDesktopStepActivity.OutcomeFailed, "{\"status\":\"failed\"}").PendingWait);

                    if (st is DesktopCyclePolicy.Push or DesktopCyclePolicy.OpenPr or DesktopCyclePolicy.Merge)
                    {
                        var unverified = s with { Attempts = new Dictionary<string, int> { ["unverified_change"] = DesktopCyclePolicy.MaxRetriesFor(s, DesktopCyclePolicy.Verify) } };
                        Record(st, DesktopCyclePolicy.Advance(unverified, WaitForDesktopStepActivity.OutcomeNeedsRevision, "{\"status\":\"needs_revision\"}").PendingWait);
                    }
                }

                // Fan-out child escalation at implement.
                var fanOutState = init with { Stage = DesktopCyclePolicy.Implement, DelegatesCoding = true };
                var childEscJson = JsonSerializer.Serialize(new[]
                {
                    new DesktopChildResult("child-1", "escalated", "blocked", "implement", "blocked"),
                }, DesktopStepMailbox.Json);
                var childEsc = DesktopCyclePolicy.Advance(fanOutState, WaitForDesktopStepActivity.OutcomeFailed, "{\"status\":\"failed\"}", childEscJson);
                Record(childEsc.Stage, childEsc.PendingWait);

                // Stuck / round-cap loop settle at settle_orchestrator without settle payload.
                foreach (var trigger in new[] { DesktopReviewProgress.StuckReason, DesktopReviewProgress.RoundCapReason })
                {
                    var settle = DesktopReviewSettle.Begin(
                        1, DesktopCyclePolicy.Review, DesktopReviewSettle.Orchestrator,
                        new List<SettleIssue> { new("f1", "major", "plan") }, 1, 0, null) with { Trigger = trigger };
                    var settled = DesktopCyclePolicy.Advance(
                        init with { Stage = DesktopCyclePolicy.SettleOrchestrator, Settle = settle },
                        WaitForDesktopStepActivity.OutcomeSucceeded,
                        "{\"status\":\"succeeded\"}");
                    Record(settled.Stage, settled.PendingWait);
                }

                if (hasFileIssue)
                {
                    var fi = DesktopCyclePolicy.Advance(
                        init with { Stage = DesktopCyclePolicy.FileIssue, Filing = filing },
                        WaitForDesktopStepActivity.OutcomeNeedsApproval,
                        "{\"status\":\"succeeded\",\"action_outcome\":\"needs_approval\"}");
                    Record(fi.Stage, fi.PendingWait);
                }
                break;
            }

            case DesktopCyclePolicy.ChildWorkflowId:
            {
                var init = DesktopCyclePolicy.Initial(
                    issueJson, isChild: true, protocolVersion: BrainCellProtocolVersion.V2,
                    acceptanceSupported: hasAcceptance, fileIssueSupported: hasFileIssue, approvalChanges: hasApprovalChanges);
                foreach (var st in stages)
                foreach (var outcome in new[]
                {
                    WaitForDesktopStepActivity.OutcomeBlocked,
                    WaitForDesktopStepActivity.OutcomeNeedsApproval,
                    WaitForDesktopStepActivity.OutcomeDenied,
                    WaitForDesktopStepActivity.OutcomeNeedsRevision,
                    WaitForDesktopStepActivity.OutcomeFailed,
                })
                {
                    var next = DesktopCyclePolicy.Advance(init with { Stage = st }, outcome, "{\"status\":\"failed\"}");
                    Record(next.Stage, next.PendingWait);
                }
                break;
            }

            case DesktopCodingPolicy.WorkflowId:
            {
                var init = DesktopCodingPolicy.Initial(
                    issueJson, isChild: false, protocolVersion: BrainCellProtocolVersion.V2,
                    fileIssueSupported: hasFileIssue, redTestsEditedSupported: hasRedTestsEdited,
                    approvalChanges: hasApprovalChanges);
                var commitStages = new HashSet<string>(StringComparer.Ordinal)
                {
                    DesktopCodingPolicy.Red, DesktopCodingPolicy.Green, DesktopCodingPolicy.Refactor,
                };
                foreach (var st in stages.Where(x => x != DesktopCodingPolicy.FileIssue))
                {
                    var s = init with { Stage = st };
                    Record(st, DesktopCodingPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeBlocked, null).PendingWait);
                    if (commitStages.Contains(st))
                    {
                        Record(st, DesktopCodingPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeNeedsApproval, null).PendingWait);
                        Record(st, DesktopCodingPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeDenied, null).PendingWait);
                    }
                    if (st is not (DesktopCodingPolicy.Settle or DesktopCodingPolicy.SettleOrchestrator or DesktopCodingPolicy.RedReview))
                    {
                        var key = DesktopCodingPolicy.BudgetKey(st);
                        var maxR = DesktopCodingPolicy.MaxRetriesFor(s, st);
                        var atLimit = s with { Redesigned = true, Attempts = new Dictionary<string, int> { [key] = maxR - 1 } };
                        // Missing evidence on succeeded receipt keeps stage == st (covers design, red, green, refactor, verify, self_review).
                        var emptySucceeded = "{\"status\":\"succeeded\"}";
                        var exhausted = DesktopCodingPolicy.Advance(atLimit, WaitForDesktopStepActivity.OutcomeSucceeded, emptySucceeded);
                        Record(exhausted.Stage, exhausted.PendingWait);

                        var firstMiss = DesktopCodingPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeSucceeded, emptySucceeded);
                        if (firstMiss.LastResultCode is { } code)
                        {
                            var same = s with { AnsweredResultCode = code };
                            var repeated = DesktopCodingPolicy.Advance(same, WaitForDesktopStepActivity.OutcomeSucceeded, emptySucceeded);
                            Record(repeated.Stage, repeated.PendingWait);
                        }
                    }
                }

                // needs_debug on green measured failures.
                var failGreen = init with
                {
                    Stage = DesktopCodingPolicy.Green,
                    Attempts = new Dictionary<string, int> { [DesktopCodingPolicy.GreenFailures] = init.MaxGreenAttempts - 1 },
                };
                var debugWait = DesktopCodingPolicy.Advance(failGreen, WaitForDesktopStepActivity.OutcomeNeedsRevision, "{\"status\":\"succeeded\",\"tests_passed\":false}");
                Record(debugWait.Stage, debugWait.PendingWait);

                // red_tests_edited via red_review + criterion_backed (no capability required).
                var redRev = init with { Stage = DesktopCodingPolicy.RedReview, ProposedRedTestsSha256 = new string('f', 64) };
                var repeatReceipt = BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    ReviewApproved = false,
                    Coding = new CodingReceipt { RedChangeRepeat = DesktopCodingPolicy.RedChangeCriterionBacked },
                });
                var redEditWait = DesktopCodingPolicy.Advance(redRev, WaitForDesktopStepActivity.OutcomeNeedsRevision, repeatReceipt);
                Record(redEditWait.Stage, redEditWait.PendingWait);

                // Capped red_review settle without settle payload (settle exhausts -> settle_orchestrator -> review_settle_person).
                foreach (var extraUsed in new[] { 0, DesktopReviewSettle.ExtraRounds })
                {
                    var team = DesktopReviewSettle.Begin(
                        1, DesktopCodingPolicy.RedReview, DesktopReviewSettle.Team,
                        new List<SettleIssue> { new("f1", "minor", "style") }, 1, extraUsed, new string('f', 64));
                    var st = init with { Stage = DesktopCodingPolicy.Settle, Settle = team };
                    for (var i = 0; i < 4 && st.Stage == DesktopCodingPolicy.Settle; i++)
                        st = DesktopCodingPolicy.Advance(st, WaitForDesktopStepActivity.OutcomeSucceeded, "{\"status\":\"succeeded\"}");
                    var afterOrc = DesktopCodingPolicy.Advance(st, WaitForDesktopStepActivity.OutcomeSucceeded, "{\"status\":\"succeeded\"}");
                    Record(afterOrc.Stage, afterOrc.PendingWait);
                }

                // Stuck / round-cap self_review loop settle without settle payload.
                foreach (var trigger in new[] { DesktopReviewProgress.StuckReason, DesktopReviewProgress.RoundCapReason })
                {
                    var settle = DesktopReviewSettle.Begin(
                        1, DesktopCodingPolicy.SelfReview, DesktopReviewSettle.Orchestrator,
                        new List<SettleIssue> { new("f1", "major", "plan") }, 1, 0, null) with { Trigger = trigger };
                    var settled = DesktopCodingPolicy.Advance(
                        init with { Stage = DesktopCodingPolicy.SettleOrchestrator, Settle = settle },
                        WaitForDesktopStepActivity.OutcomeSucceeded,
                        "{\"status\":\"succeeded\"}");
                    Record(settled.Stage, settled.PendingWait);
                }

                if (hasFileIssue)
                {
                    var fi = DesktopCodingPolicy.Advance(
                        init with { Stage = DesktopCodingPolicy.FileIssue, Filing = filing },
                        WaitForDesktopStepActivity.OutcomeNeedsApproval,
                        "{\"status\":\"succeeded\",\"action_outcome\":\"needs_approval\"}");
                    Record(fi.Stage, fi.PendingWait);
                }
                break;
            }

            case DesktopDebugPolicy.WorkflowId:
            {
                var init = DesktopDebugPolicy.Initial(
                    protocolVersion: BrainCellProtocolVersion.V2, fileIssueSupported: hasFileIssue, approvalChanges: hasApprovalChanges);

                // intake clarifying_questions
                var clarifyReceipt = BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10 } },
                    Debug = new DebugReceipt
                    {
                        Verdict = DesktopDebugPolicy.VerdictClarify,
                        Environment = DesktopDebugPolicy.EnvLocal,
                        Questions = new() { new WaitQuestion { Text = "Which env?" } },
                    },
                });
                var clarified = DesktopDebugPolicy.Advance(init with { Stage = DesktopDebugPolicy.Intake }, WaitForDesktopStepActivity.OutcomeSucceeded, clarifyReceipt);
                Record(clarified.Stage, clarified.PendingWait);

                // reproduce not_reproduced
                var reproReceipt = BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10 } },
                    Debug = new DebugReceipt
                    {
                        Checks = new() { new DebugCheck { Check = "repro", Status = DesktopDebugPolicy.CheckDone, Commands = 1 } },
                        Reproduced = false,
                    },
                });
                var notRepro = DesktopDebugPolicy.Advance(
                    init with { Stage = DesktopDebugPolicy.Reproduce, ReproAttempts = init.MaxReproAttempts - 1 },
                    WaitForDesktopStepActivity.OutcomeSucceeded, reproReceipt);
                Record(notRepro.Stage, notRepro.PendingWait);

                // hypothesize no_root_cause
                var emptyHyp = BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10 } },
                    Debug = new DebugReceipt { Hypotheses = new() },
                });
                var noCause = DesktopDebugPolicy.Advance(
                    init with { Stage = DesktopDebugPolicy.Hypothesize, Rounds = init.MaxRounds - 1 },
                    WaitForDesktopStepActivity.OutcomeSucceeded, emptyHyp);
                Record(noCause.Stage, noCause.PendingWait);

                // Per-stage blocked, step_failed, evidence_missing, same_result_after_answer.
                var zeroDoc = BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 0 } },
                });
                foreach (var st in stages.Where(x => x != DesktopDebugPolicy.FileIssue))
                {
                    var s = init with { Stage = st };
                    Record(st, DesktopDebugPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeBlocked, null).PendingWait);
                    var atLimit = s with { Attempts = new Dictionary<string, int> { [st] = init.RetryLimit } };
                    Record(st, DesktopDebugPolicy.Advance(atLimit, WaitForDesktopStepActivity.OutcomeFailed, null).PendingWait);
                    Record(st, DesktopDebugPolicy.Advance(atLimit, WaitForDesktopStepActivity.OutcomeSucceeded, zeroDoc).PendingWait);
                    var same = s with { AnsweredResultCode = $"{st}|step_failed" };
                    Record(st, DesktopDebugPolicy.Advance(same, WaitForDesktopStepActivity.OutcomeFailed, null).PendingWait);
                }

                // fix_rejected and fix_masks_symptom from SendBackToFix.
                var fixOver = init with { Stage = DesktopDebugPolicy.Verify, FixRounds = init.MaxFixRounds, Rehypothesized = true };
                var verifyChecks = DesktopDebugPolicy.RequiredChecks[DesktopDebugPolicy.Verify].Report
                    .Select(c => new DebugCheck { Check = c, Status = DesktopDebugPolicy.CheckDone, Commands = 1 }).ToList();
                var fixRejReceipt = BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10 } },
                    TestsPassed = false,
                    Debug = new DebugReceipt { Checks = verifyChecks, ReproPassed = true, MatchesRootCause = true, Masking = new() },
                });
                var fixRej = DesktopDebugPolicy.Advance(fixOver, WaitForDesktopStepActivity.OutcomeNeedsRevision, fixRejReceipt);
                Record(fixRej.Stage, fixRej.PendingWait);

                var fixMaskReceipt = BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10 } },
                    TestsPassed = true,
                    Debug = new DebugReceipt { Checks = verifyChecks, ReproPassed = true, MatchesRootCause = true, Masking = new() { "catch_all" } },
                });
                var fixMask = DesktopDebugPolicy.Advance(fixOver, WaitForDesktopStepActivity.OutcomeSucceeded, fixMaskReceipt);
                Record(fixMask.Stage, fixMask.PendingWait);

                // Stuck / round-cap fix review loop settle without settle payload.
                foreach (var trigger in new[] { DesktopReviewProgress.StuckReason, DesktopReviewProgress.RoundCapReason })
                {
                    var settle = DesktopReviewSettle.Begin(
                        1, DesktopDebugPolicy.Review, DesktopReviewSettle.Orchestrator,
                        new List<SettleIssue> { new("f1", "major", "correctness") }, 1, 0, null) with { Trigger = trigger };
                    var settled = DesktopDebugPolicy.Advance(
                        init with { Stage = DesktopDebugPolicy.SettleOrchestrator, Settle = settle },
                        WaitForDesktopStepActivity.OutcomeSucceeded,
                        "{\"status\":\"succeeded\"}");
                    Record(settled.Stage, settled.PendingWait);
                }

                if (hasFileIssue)
                {
                    var fi = DesktopDebugPolicy.Advance(
                        init with { Stage = DesktopDebugPolicy.FileIssue, Filing = filing },
                        WaitForDesktopStepActivity.OutcomeNeedsApproval,
                        "{\"status\":\"succeeded\",\"action_outcome\":\"needs_approval\"}");
                    Record(fi.Stage, fi.PendingWait);
                }
                break;
            }
        }

        return found;
    }

    private static DesktopFiling SampleFiling() => new()
    {
        Kind = DesktopFindingRisk.KnownIssue,
        When = DesktopFindingRisk.WhenBacklog,
        By = DesktopLoopSettle.ByOrchestrator,
        Title = "Probe",
        Body = "Probe",
        Labels = new[] { DesktopFileIssue.KnownIssueLabel },
    };

    private static IEnumerable<string> SharedPolicyStages()
        => new[] { DesktopFileIssue.Stage, DesktopReviewSettle.TeamStage, DesktopReviewSettle.OrchestratorStage };

    private static IEnumerable<string> PolicyStringConstants(Type policyType)
        => policyType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy)
            .Where(f => f.IsLiteral && !f.IsInitOnly && f.FieldType == typeof(string))
            .Select(f => (string?)f.GetRawConstantValue())
            .Where(v => !string.IsNullOrEmpty(v))
            .Select(v => v!)
            .Distinct(StringComparer.Ordinal);

    private static bool AcceptsStep(Func<InternalStep> build, string stage)
    {
        try
        {
            return build().StageId == stage;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool AcceptsTriageStep(DesktopTriageState init, string stage)
    {
        if (AcceptsStep(() => DesktopTriagePolicy.StepFor(init with { Stage = stage }), stage))
            return true;
        for (var i = 0; i < 8; i++)
        {
            try
            {
                if (DesktopTriagePolicy.StepFor(init with { Stage = stage, ReviewIndex = i }).StageId == stage)
                    return true;
            }
            catch (InvalidOperationException) { }
            catch (IndexOutOfRangeException) { break; }
        }
        return false;
    }

    // ── Flow navigation through the real bridge ─────────────────────────

    private Task<InternalCellDirectiveResponse> ReachStageAsync(ContractFlow flow, string targetStage)
        => flow.Flow switch
        {
            DesktopRequirementsPolicy.WorkflowId => ReachRequirementsAsync(flow, targetStage),
            DesktopTriagePolicy.WorkflowId => ReachTriageAsync(flow, targetStage),
            DesktopCyclePolicy.RootWorkflowId => ReachIssueCycleAsync(flow, targetStage),
            DesktopCyclePolicy.ChildWorkflowId => ReachSubtaskAsync(flow, targetStage),
            DesktopCodingPolicy.WorkflowId => ReachCodingAsync(flow, targetStage),
            DesktopDebugPolicy.WorkflowId => ReachDebugAsync(flow, targetStage),
            _ => throw new InvalidOperationException($"Unknown flow '{flow.Flow}'."),
        };

    private async Task<InternalCellDirectiveResponse> ReachRequirementsAsync(ContractFlow flow, string target)
    {
        var r = await StartAsync(flow.Flow);
        if (target == DesktopRequirementsPolicy.Assess) return r;

        if (target == DesktopRequirementsPolicy.Write)
        {
            return await NextOkAsync(r, DesktopRequirementsPolicy.Assess, new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                Requirements = new RequirementsReceipt { Verdict = DesktopRequirementsPolicy.VerdictProceed },
            });
        }

        r = await NextOkAsync(r, DesktopRequirementsPolicy.Assess, ReportFor(flow, DesktopRequirementsPolicy.Assess));
        if (target == DesktopRequirementsPolicy.Ask) return r;

        r = await NextOkAsync(r, DesktopRequirementsPolicy.Ask, ReportFor(flow, DesktopRequirementsPolicy.Ask));
        var wait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        r = await RespondOkAsync(r, wait.WaitId, DesktopRequirementsPolicy.ChoiceAnswer, answer: "The short one");
        if (target == DesktopRequirementsPolicy.Incorporate) return r;

        throw new InvalidOperationException($"Unknown desktop-requirements stage '{target}'.");
    }

    private async Task<InternalCellDirectiveResponse> ReachTriageAsync(ContractFlow flow, string target)
    {
        var r = await StartAsync(flow.Flow);
        if (target == DesktopTriagePolicy.Mark) return r;

        r = await NextOkAsync(r, DesktopTriagePolicy.Mark, ReportFor(flow, DesktopTriagePolicy.Mark));
        if (target == DesktopTriagePolicy.Context) return r;

        r = await NextOkAsync(r, DesktopTriagePolicy.Context, ReportFor(flow, DesktopTriagePolicy.Context));
        if (target == DesktopTriagePolicy.Score) return r;

        if (target is DesktopTriagePolicy.Ask or DesktopTriagePolicy.Fold)
        {
            r = await NextOkAsync(r, DesktopTriagePolicy.Score, ReportFor(flow, DesktopTriagePolicy.Score));
            if (target == DesktopTriagePolicy.Ask) return r;

            r = await NextOkAsync(r, DesktopTriagePolicy.Ask, ReportFor(flow, DesktopTriagePolicy.Ask));
            var wait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
            return await RespondOkAsync(r, wait.WaitId, "answer", answer: "Clarified details");
        }

        r = await NextOkAsync(r, DesktopTriagePolicy.Score, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Triage = new TriageReceipt { Clarity = "clear" },
        });
        if (target == DesktopTriagePolicy.Criteria) return r;

        r = await NextOkAsync(r, DesktopTriagePolicy.Criteria, ReportFor(flow, DesktopTriagePolicy.Criteria));
        if (target == DesktopTriagePolicy.Draft) return r;

        var needsSplit = target is DesktopTriagePolicy.Decompose or DesktopTriagePolicy.CreateChildren;
        var draftNode = flow.Steps.Single(s => s.Stage == DesktopTriagePolicy.Draft).Report.DeepClone().AsObject();
        if (needsSplit)
            draftNode["triage"]!.AsObject()["split"] = true;
        r = await NextOkAsync(r, DesktopTriagePolicy.Draft, ParseReceipt(draftNode));

        var reviewSeats = new[]
        {
            "decision.review.developer",
            "decision.review.tester",
            "decision.review.security",
            "decision.review.devops",
        };
        foreach (var seat in reviewSeats)
        {
            if (target == seat) return r;
            r = await NextOkAsync(r, seat, ReportFor(flow, seat));
        }

        if (needsSplit)
        {
            if (target == DesktopTriagePolicy.Decompose) return r;
            r = await NextOkAsync(r, DesktopTriagePolicy.Decompose, ReportFor(flow, DesktopTriagePolicy.Decompose));
            if (target == DesktopTriagePolicy.CreateChildren) return r;
        }

        if (target == DesktopTriagePolicy.WriteLabels) return r;
        r = await NextOkAsync(r, DesktopTriagePolicy.WriteLabels, ReportFor(flow, DesktopTriagePolicy.WriteLabels));
        if (target == DesktopTriagePolicy.Unmark) return r;

        throw new InvalidOperationException($"Unknown desktop-triage stage '{target}'.");
    }

    private async Task<InternalCellDirectiveResponse> ReachIssueCycleAsync(ContractFlow flow, string target)
    {
        var r = await StartAsync(flow.Flow, labels: new List<string> { "tamma:chore" });
        if (target == DesktopCyclePolicy.Plan) return r;

        r = await NextOkAsync(r, DesktopCyclePolicy.Plan, ReportFor(flow, DesktopCyclePolicy.Plan));
        if (target == DesktopCyclePolicy.Implement) return r;

        r = await NextOkAsync(r, DesktopCyclePolicy.Implement, ReportFor(flow, DesktopCyclePolicy.Implement));
        if (target == DesktopCyclePolicy.Verify) return r;

        if (target == DesktopCyclePolicy.Repair)
        {
            return await NextOkAsync(r, DesktopCyclePolicy.Verify, new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                TestsPassed = false,
                LintPassed = true,
                Notes = "Verification failed.",
            });
        }

        r = await NextOkAsync(r, DesktopCyclePolicy.Verify, ReportFor(flow, DesktopCyclePolicy.Verify));
        if (target == DesktopCyclePolicy.Sync) return r;

        r = await NextOkAsync(r, DesktopCyclePolicy.Sync, ReportFor(flow, DesktopCyclePolicy.Sync));
        if (target == DesktopCyclePolicy.Review) return r;

        if (target == DesktopCyclePolicy.FileIssue)
        {
            for (var round = 0; round < 12 && StageOf(r) != DesktopCyclePolicy.SettleOrchestrator; round++)
            {
                r = StageOf(r) switch
                {
                    DesktopCyclePolicy.Review => await NextOkAsync(r, DesktopCyclePolicy.Review, new StepReceipt
                    {
                        Status = ReceiptStatus.NeedsRevision,
                        ReviewApproved = false,
                        ReviewIssues = new() { new ReviewIssueRef { Id = "example-1", Severity = "major", Category = "plan" } },
                    }),
                    DesktopCyclePolicy.Verify => await NextOkAsync(r, DesktopCyclePolicy.Verify, ReportFor(flow, DesktopCyclePolicy.Verify)),
                    DesktopCyclePolicy.Sync => await NextOkAsync(r, DesktopCyclePolicy.Sync, new StepReceipt { Status = ReceiptStatus.Succeeded, Changed = false }),
                    var st => await NextOkAsync(r, st!, ReportFor(flow, st!)),
                };
            }
            StageOf(r).Should().Be(DesktopCyclePolicy.SettleOrchestrator);
            r = await NextOkAsync(r, DesktopCyclePolicy.SettleOrchestrator, new StepReceipt { Status = ReceiptStatus.Succeeded });
            var stuckWait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
            return await RespondOkAsync(r, stuckWait.WaitId, DesktopLoopSettle.ChoiceKnownIssue);
        }

        r = await NextOkAsync(r, DesktopCyclePolicy.Review, ReportFor(flow, DesktopCyclePolicy.Review));
        if (target == DesktopCyclePolicy.Push) return r;

        r = await NextOkAsync(r, DesktopCyclePolicy.Push, ReportFor(flow, DesktopCyclePolicy.Push));
        if (target == DesktopCyclePolicy.OpenPr) return r;

        r = await NextOkAsync(r, DesktopCyclePolicy.OpenPr, ReportFor(flow, DesktopCyclePolicy.OpenPr));
        if (target == DesktopCyclePolicy.Merge) return r;

        throw new InvalidOperationException($"Unknown desktop-issue-cycle stage '{target}'.");
    }

    private async Task<InternalCellDirectiveResponse> ReachSubtaskAsync(ContractFlow flow, string target)
    {
        var parent = await StartAsync(
            DesktopCyclePolicy.RootWorkflowId,
            labels: new List<string> { "tamma:chore", "fanout" });
        parent = await NextOkAsync(parent, DesktopCyclePolicy.Plan, new StepReceipt { Status = ReceiptStatus.Succeeded });
        var child = parent.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.First();
        child.WorkflowId.Should().Be(DesktopCyclePolicy.ChildWorkflowId);

        var r = new InternalCellDirectiveResponse
        {
            ElsaInstanceId = child.ElsaInstanceId,
            BookmarkToken = child.BookmarkToken,
            WorkflowVersion = parent.WorkflowVersion,
            PackVersion = parent.PackVersion,
            Decision = new InternalCellDecision.Execute(child.Step),
            RunContext = parent.RunContext,
        };
        if (target == DesktopCyclePolicy.Implement) return r;

        r = await NextOkAsync(r, DesktopCyclePolicy.Implement, ReportFor(flow, DesktopCyclePolicy.Implement));
        if (target == DesktopCyclePolicy.Verify) return r;

        if (target == DesktopCyclePolicy.Repair)
        {
            return await NextOkAsync(r, DesktopCyclePolicy.Verify, new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                TestsPassed = false,
                LintPassed = true,
                Notes = "Verification failed.",
            });
        }

        throw new InvalidOperationException($"Unknown desktop-subtask stage '{target}'.");
    }

    private async Task<InternalCellDirectiveResponse> ReachCodingAsync(ContractFlow flow, string target)
    {
        var r = await StartAsync(flow.Flow);
        if (target == DesktopCodingPolicy.Design) return r;

        r = await NextOkAsync(r, DesktopCodingPolicy.Design, ReportFor(flow, DesktopCodingPolicy.Design));
        if (target == DesktopCodingPolicy.Red) return r;

        r = await NextOkAsync(r, DesktopCodingPolicy.Red, ReportFor(flow, DesktopCodingPolicy.Red));
        if (target == DesktopCodingPolicy.Green) return r;

        if (target == DesktopCodingPolicy.RedReview)
        {
            var editedGreen = flow.Steps.Single(s => s.Stage == DesktopCodingPolicy.Green).Report.DeepClone().AsObject();
            editedGreen["coding"]!.AsObject()["red_tests_sha256"] = new string('f', 64);
            editedGreen["coding"]!.AsObject()["red_change_reason"] = "The test asserted a removed error code.";
            return await NextOkAsync(r, DesktopCodingPolicy.Green, ParseReceipt(editedGreen));
        }

        r = await NextOkAsync(r, DesktopCodingPolicy.Green, ReportFor(flow, DesktopCodingPolicy.Green));
        if (target == DesktopCodingPolicy.Refactor) return r;

        r = await NextOkAsync(r, DesktopCodingPolicy.Refactor, ReportFor(flow, DesktopCodingPolicy.Refactor));
        if (target == DesktopCodingPolicy.Verify) return r;

        r = await NextOkAsync(r, DesktopCodingPolicy.Verify, ReportFor(flow, DesktopCodingPolicy.Verify));
        if (target == DesktopCodingPolicy.SelfReview) return r;

        if (target == DesktopCodingPolicy.FileIssue)
        {
            for (var round = 0; round < 6 && StageOf(r) != DesktopCodingPolicy.SettleOrchestrator; round++)
            {
                var rej = flow.Steps.Single(s => s.Stage == DesktopCodingPolicy.SelfReview).Report.DeepClone().AsObject();
                rej["review_approved"] = false;
                rej["tests_passed"] = true;
                rej["review_issues"] = new JsonArray(new JsonObject
                {
                    ["id"] = "example-1",
                    ["severity"] = "major",
                    ["category"] = "plan",
                });
                rej["coding"]!.AsObject()["tests_total"] = 1;
                rej["coding"]!.AsObject()["change_sha256"] = new string((char)('1' + round), 64);
                r = await NextOkAsync(r, DesktopCodingPolicy.SelfReview, ParseReceipt(rej));
                if (StageOf(r) != DesktopCodingPolicy.Green) break;

                var g = flow.Steps.Single(s => s.Stage == DesktopCodingPolicy.Green).Report.DeepClone().AsObject();
                g["coding"]!.AsObject()["tests_total"] = 1;
                g["coding"]!.AsObject()["change_sha256"] = new string((char)('a' + round), 64);
                r = await NextOkAsync(r, DesktopCodingPolicy.Green, ParseReceipt(g));

                var v = flow.Steps.Single(s => s.Stage == DesktopCodingPolicy.Verify).Report.DeepClone().AsObject();
                v["coding"]!.AsObject()["tests_total"] = 1;
                r = await NextOkAsync(r, DesktopCodingPolicy.Verify, ParseReceipt(v));
            }

            StageOf(r).Should().Be(DesktopCodingPolicy.SettleOrchestrator);
            r = await NextOkAsync(r, DesktopCodingPolicy.SettleOrchestrator, new StepReceipt { Status = ReceiptStatus.Succeeded });
            var stuckWait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
            return await RespondOkAsync(r, stuckWait.WaitId, DesktopLoopSettle.ChoiceKnownIssue);
        }

        throw new InvalidOperationException($"Unknown desktop-coding stage '{target}'.");
    }

    private async Task<InternalCellDirectiveResponse> ReachDebugAsync(ContractFlow flow, string target)
    {
        var r = await StartAsync(flow.Flow);
        if (target == DesktopDebugPolicy.Intake) return r;

        r = await NextOkAsync(r, DesktopDebugPolicy.Intake, ReportFor(flow, DesktopDebugPolicy.Intake));
        if (target == DesktopDebugPolicy.Gather) return r;

        if (target == DesktopDebugPolicy.Instrument)
        {
            var thin = flow.Steps.Single(s => s.Stage == DesktopDebugPolicy.Gather).Report.DeepClone().AsObject();
            thin["debug"]!.AsObject()["evidence"] = DesktopDebugPolicy.EvidenceThin;
            return await NextOkAsync(r, DesktopDebugPolicy.Gather, ParseReceipt(thin));
        }

        r = await NextOkAsync(r, DesktopDebugPolicy.Gather, ReportFor(flow, DesktopDebugPolicy.Gather));
        if (target == DesktopDebugPolicy.Reproduce) return r;

        r = await NextOkAsync(r, DesktopDebugPolicy.Reproduce, ReportFor(flow, DesktopDebugPolicy.Reproduce));
        if (target == DesktopDebugPolicy.Hypothesize) return r;

        r = await NextOkAsync(r, DesktopDebugPolicy.Hypothesize, ReportFor(flow, DesktopDebugPolicy.Hypothesize));
        if (target == DesktopDebugPolicy.Experiment) return r;

        r = await NextOkAsync(r, DesktopDebugPolicy.Experiment, ReportFor(flow, DesktopDebugPolicy.Experiment));
        if (target == DesktopDebugPolicy.RootCauseStage) return r;

        r = await NextOkAsync(r, DesktopDebugPolicy.RootCauseStage, ReportFor(flow, DesktopDebugPolicy.RootCauseStage));
        if (target == DesktopDebugPolicy.RootCauseReview) return r;

        r = await NextOkAsync(r, DesktopDebugPolicy.RootCauseReview, ReportFor(flow, DesktopDebugPolicy.RootCauseReview));
        if (target == DesktopDebugPolicy.Fix) return r;

        r = await NextOkAsync(r, DesktopDebugPolicy.Fix, ReportFor(flow, DesktopDebugPolicy.Fix));
        if (target == DesktopDebugPolicy.Verify) return r;

        r = await NextOkAsync(r, DesktopDebugPolicy.Verify, ReportFor(flow, DesktopDebugPolicy.Verify));
        if (target == DesktopDebugPolicy.Review) return r;

        if (target == DesktopDebugPolicy.FileIssue)
        {
            for (var round = 0; round < 6 && StageOf(r) != DesktopDebugPolicy.SettleOrchestrator; round++)
            {
                r = await NextOkAsync(r, DesktopDebugPolicy.Review, new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    ReviewApproved = false,
                    ReviewIssues = new()
                    {
                        new ReviewIssueRef { Id = "example-1", Severity = "major", Category = "correctness" },
                    },
                });
                if (StageOf(r) != DesktopDebugPolicy.Fix) break;

                var fixNode = flow.Steps.Single(s => s.Stage == DesktopDebugPolicy.Fix).Report.DeepClone().AsObject();
                fixNode["documents"]!.AsArray()[0]!.AsObject()["sha256"] = new string((char)('a' + round), 64);
                r = await NextOkAsync(r, DesktopDebugPolicy.Fix, ParseReceipt(fixNode));
                r = await NextOkAsync(r, DesktopDebugPolicy.Verify, ReportFor(flow, DesktopDebugPolicy.Verify));
            }

            StageOf(r).Should().Be(DesktopDebugPolicy.SettleOrchestrator);
            r = await NextOkAsync(r, DesktopDebugPolicy.SettleOrchestrator, new StepReceipt { Status = ReceiptStatus.Succeeded });
            var stuckWait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
            return await RespondOkAsync(r, stuckWait.WaitId, DesktopLoopSettle.ChoiceKnownIssue);
        }

        throw new InvalidOperationException($"Unknown desktop-debug stage '{target}'.");
    }

    // ── Bridge & JSON helpers ───────────────────────────────────────────

    private async Task<InternalCellDirectiveResponse> StartAsync(
        string workflowId,
        List<string>? labels = null,
        string protocol = "v2")
    {
        var capabilities = DeclaredCapabilitiesByFlow[workflowId];
        var seq = Interlocked.Increment(ref _runSeq);
        var request = new InternalCellStartRequest
        {
            RunId = $"contract-{seq}",
            Caller = Caller(),
            WorkflowId = workflowId,
            Issue = new IssueContext
            {
                Title = "Contract step test task",
                Summary = "Exercise step contract through the bridge.",
                Labels = labels ?? new List<string>(),
            },
            ProtocolVersion = protocol,
            RunContext = new RunContext
            {
                DeviceId = "dev-contract",
                ThreadId = $"thread-{seq}",
                ProjectId = "prj-contract",
                Origin = RunOrigin.Chat,
            },
            Capabilities = capabilities.ToList(),
        };
        var result = await Bridge(b => b.StartAsync(request, default));
        result.Ok.Should().BeTrue($"start '{workflowId}' failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private Task<BrainCellResult<InternalCellDirectiveResponse>> SubmitReceiptAsync(
        InternalCellDirectiveResponse current, string stageId, StepReceipt receipt)
        => Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "contract",
            Caller = Caller(),
            ElsaInstanceId = current.ElsaInstanceId,
            BookmarkToken = current.BookmarkToken,
            StepSeq = 1,
            StageId = stageId,
            Receipt = receipt,
        }, default));

    private async Task<InternalCellDirectiveResponse> NextOkAsync(
        InternalCellDirectiveResponse current, string stageId, StepReceipt receipt)
    {
        StageOf(current).Should().Be(stageId);
        var result = await SubmitReceiptAsync(current, stageId, receipt);
        result.Ok.Should().BeTrue($"next-step at '{stageId}' failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<InternalCellDirectiveResponse> RespondOkAsync(
        InternalCellDirectiveResponse current, string waitId, string choice, string? answer = null)
    {
        var result = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "contract",
            Caller = Caller(),
            ElsaInstanceId = current.ElsaInstanceId,
            BookmarkToken = current.BookmarkToken,
            WaitId = waitId,
            Choice = choice,
            Answer = answer,
            AnsweredBy = AnsweredBy.User,
        }, default));
        result.Ok.Should().BeTrue($"respond '{choice}' failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<BrainCellResult<T>> Bridge<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
    {
        using var scope = _provider.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    private static InternalCaller Caller() => new()
    {
        TenantId = Tenant,
        SeatId = Seat,
        SeatTier = SeatTier.Pro,
        Pool = CellPool.Desktop,
    };

    private static string? StageOf(InternalCellDirectiveResponse response)
        => response.Decision is InternalCellDecision.Execute e ? e.Step.StageId : null;

    private static StepReceipt ReportFor(ContractFlow flow, string stageId)
        => ParseReceipt(flow.Steps.Single(s => s.Stage == stageId).Report);

    private static StepReceipt ParseReceipt(JsonObject obj)
        => BrainCellWire.Deserialize<StepReceipt>(obj.ToJsonString());

    /// <summary>Removes the JSON value referenced by an RFC 6901 JSON Pointer from <paramref name="root"/>.</summary>
    private static bool RemoveJsonPointer(JsonObject root, string pointer)
    {
        if (string.IsNullOrEmpty(pointer) || pointer[0] != '/') return false;
        var segments = pointer[1..].Split('/')
            .Select(s => s.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal))
            .ToArray();

        JsonNode? current = root;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            current = current switch
            {
                JsonObject obj => obj[segments[i]],
                JsonArray arr when int.TryParse(segments[i], out var idx) && idx >= 0 && idx < arr.Count => arr[idx],
                _ => null,
            };
            if (current is null) return false;
        }

        var last = segments[^1];
        switch (current)
        {
            case JsonObject obj:
                return obj.Remove(last);
            case JsonArray arr when int.TryParse(last, out var idx) && idx >= 0 && idx < arr.Count:
                arr.RemoveAt(idx);
                return true;
            default:
                return false;
        }
    }
}
