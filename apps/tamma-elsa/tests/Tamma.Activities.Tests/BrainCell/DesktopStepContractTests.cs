using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
/// (<c>Fixtures/contract/server-steps.v1.json</c>). Drives the real bridge and policies with sample
/// workflow definitions using the protocol and capabilities declared in the contract file.
/// <c>research</c> is a catalog flow (not built into this engine) and is excluded explicitly.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class DesktopStepContractTests
{
    private const string PinnedSha256 = "e3380efa62435dff19cab39f0de1cea685076c7a07516a57f4e7d4111a5c7f71";
    private const string Tenant = "tenant-contract";
    private const string Seat = "seat-contract";

    /// <summary>Catalog flows present in the contract file that are not built into this engine.</summary>
    private static readonly IReadOnlyDictionary<string, string> ExcludedCatalogFlows =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["research"] = "catalog flow loaded from the external flow store, not a built-in engine flow",
        };

    /// <summary>Built-in flows registered in <see cref="ElsaBrainCellBridgeService"/> that are outside the desktop step contract.</summary>
    private static readonly IReadOnlyDictionary<string, string> BuiltInFlowsOutsideContract =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [RepoGitPolicy.GitCommitPushId] = "standalone repo-git flow, not part of the desktop step contract",
            [RepoGitPolicy.RepoHygieneId] = "standalone repo-git flow, not part of the desktop step contract",
        };

    /// <summary>
    /// Capabilities declared for each built-in flow in the contract. Kept in sync with
    /// <c>server-steps.v1.json</c>; start requests read capabilities directly from the contract file.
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

    /// <summary>
    /// Execute stages deliberately omitted from the contract's step list, keyed by (flow, stage)
    /// (the file has no complete report for them while clients send no settle answer). Their behaviour
    /// without a settle answer is verified separately against each flow's <c>questions</c> list.
    /// </summary>
    private static readonly HashSet<(string Flow, string Stage)> StagesNotCoveredYet = new()
    {
        (DesktopCyclePolicy.RootWorkflowId, DesktopReviewSettle.OrchestratorStage),
        (DesktopCodingPolicy.WorkflowId, DesktopReviewSettle.TeamStage),
        (DesktopCodingPolicy.WorkflowId, DesktopReviewSettle.OrchestratorStage),
        (DesktopDebugPolicy.WorkflowId, DesktopReviewSettle.TeamStage),
        (DesktopDebugPolicy.WorkflowId, DesktopReviewSettle.OrchestratorStage),
    };

    /// <summary>
    /// Engine stages not probed for a given flow under the contract's protocol and capabilities,
    /// each with an explicit reason so no stage is skipped silently.
    /// </summary>
    private static readonly IReadOnlyDictionary<(string Flow, string Stage), string> NonProbedStages =
        new Dictionary<(string Flow, string Stage), string>
        {
            [(DesktopRequirementsPolicy.WorkflowId, DesktopRequirementsPolicy.Approve)] = "wait-only stage (plan_decision), never handed out as execute",
            [(DesktopTriagePolicy.WorkflowId, DesktopTriagePolicy.SplitDecide)] = "v3-only triage stage; contract steps use protocol v2",
            [(DesktopTriagePolicy.WorkflowId, DesktopTriagePolicy.PentesterReviewStage)] = "v3-only triage review seat; contract steps use protocol v2",
            [(DesktopTriagePolicy.WorkflowId, "split.review.product_owner")] = "v3-only triage split review seat; contract steps use protocol v2",
            [(DesktopTriagePolicy.WorkflowId, "split.review.tester")] = "v3-only triage split review seat; contract steps use protocol v2",
            [(DesktopTriagePolicy.WorkflowId, "split.review.pentester")] = "v3-only triage split review seat; contract steps use protocol v2",
            [(DesktopTriagePolicy.WorkflowId, "split.review.devops")] = "v3-only triage split review seat; contract steps use protocol v2",
            [(DesktopCyclePolicy.RootWorkflowId, DesktopCyclePolicy.Accept)] = "requires capability 'acceptance', not declared in contract",
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.VerifyRefusal)] = "requires capability 'refusal_dispute', not declared in contract",
        };

    /// <summary>
    /// Call fields whose values vary per run/finding and are normalized before deep equality.
    /// Every other field on every call type is compared verbatim.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, HashSet<string>> VariableCallFields =
        new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["file_issue"] = new(StringComparer.Ordinal) { "title", "body", "finding_ids" },
        };

    private static readonly HashSet<string> ReceiptContainers = new(StringComparer.Ordinal)
    {
        "coding", "debug", "triage", "requirements",
    };

    /// <summary>
    /// Index-normalized inner fields inside array elements that are required for that element to be
    /// valid; every other nested field across all array elements in a contract report is exercised as optional.
    /// </summary>
    private static readonly HashSet<string> RequiredInnerFields = new(StringComparer.Ordinal)
    {
        "/documents/*/kind",
        "/documents/*/sha256",
        "/documents/*/byte_len",
        "/requirements/questions/*/text",
        "/coding/checks/*/id",
        "/coding/checks/*/status",
        "/coding/checks/*/evidence",
        "/debug/checks/*/check",
        "/debug/checks/*/status",
        "/debug/checks/*/commands",
        "/debug/hypotheses/*/id",
        "/debug/hypotheses/*/rank",
        "/debug/results/*/id",
        "/debug/results/*/result",
        "/debug/results/*/predicted",
        "/debug/results/*/variables",
    };

    private static bool IsRequiredInnerField(string pointer)
        => RequiredInnerFields.Contains(Regex.Replace(pointer, @"/\d+(?=/|$)", "/*"));

    /// <summary>
    /// Steps whose contract report includes <c>action_outcome</c> while their step definition declares no action
    /// call (<c>git_action</c> or <c>file_issue</c>), so <see cref="WaitForDesktopStepActivity.AttributeActionOutcomes"/>
    /// records no <c>action.outcome</c> ledger event. Kept explicit so every other action-reporting step stays checked.
    /// </summary>
    private static readonly IReadOnlyDictionary<(string Flow, string Stage), string> StepsWithoutAttributedActionOutcome =
        new Dictionary<(string Flow, string Stage), string>
        {
            [(DesktopCyclePolicy.RootWorkflowId, DesktopCyclePolicy.Sync)] =
                "sync declares only a provider_turn call (no git_action), so AttributeActionOutcomes records no action.outcome event",
        };

    private static readonly string FilePath = Path.Combine(
        AppContext.BaseDirectory, "BrainCell", "Fixtures", "contract", "server-steps.v1.json");

    private ElsaRuntimeHarness.Host _provider = null!;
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
        _provider = await ElsaRuntimeHarness.StartHostAsync(services);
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
        public string[] Choices => ChoicesCsv.Length == 0 ? Array.Empty<string>() : ChoicesCsv.Split(',');

        public static ContractQuestion Create(string stage, string kind, string reasonCode, IEnumerable<string> choices)
            => new(stage, kind, reasonCode, string.Join(",", choices));

        public override string ToString() => $"{Stage} ({Kind}/{ReasonCode}: [{ChoicesCsv}])";
    }

    private sealed record MissingOutcome(string Kind, string? Target = null, int? StatusCode = null, string? ErrorCode = null)
    {
        public static readonly MissingOutcome StayOnStage = new("stay");
        public static MissingOutcome SendBackTo(string stage) => new("send_back", Target: stage);
        public static MissingOutcome FallbackTo(string signature) => new("fallback", Target: signature);
        public static MissingOutcome Refused(int statusCode, string errorCode) => new("refused", StatusCode: statusCode, ErrorCode: errorCode);
    }

    private static List<string> LoadAllFlowIds()
    {
        var root = JsonNode.Parse(File.ReadAllText(FilePath))!.AsObject();
        return root["flows"]!.AsArray().Select(n => n!.AsObject()["flow"]!.GetValue<string>()).ToList();
    }

    private static List<ContractFlow> LoadBuiltInFlows()
    {
        var root = JsonNode.Parse(File.ReadAllText(FilePath))!.AsObject();
        var flows = new List<ContractFlow>();
        foreach (var node in root["flows"]!.AsArray())
        {
            var o = node!.AsObject();
            var flowId = o["flow"]!.GetValue<string>();
            if (ExcludedCatalogFlows.ContainsKey(flowId)) continue;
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

    private static string WireKind(HumanWaitKind kind)
        => JsonNode.Parse(BrainCellWire.Serialize(kind))!.GetValue<string>();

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
            var seen = new HashSet<string>(StringComparer.Ordinal);

            void Collect(JsonNode node, string prefix)
            {
                if (node is not JsonObject obj) return;
                foreach (var (key, value) in obj)
                {
                    if (prefix.Length == 0 && key == "status") continue;
                    var ptr = $"{prefix}/{key}";
                    if (prefix.Length == 0 && key == "documents" && value is JsonArray docs)
                    {
                        for (var i = 0; i < docs.Count; i++)
                        {
                            var docPtr = $"/documents/{i}";
                            if (!IsCoveredByNeeds(docPtr, needs))
                                seen.Add(docPtr);
                            else if (docs[i] is JsonObject docObj)
                                Collect(docObj, docPtr);
                        }
                        continue;
                    }
                    if (prefix.Length == 0 && ReceiptContainers.Contains(key) && value is JsonObject nested)
                    {
                        Collect(nested, ptr);
                        continue;
                    }
                    if (!IsCoveredByNeeds(ptr, needs) && !IsRequiredInnerField(ptr))
                        seen.Add(ptr);
                    if (value is JsonObject childObj)
                    {
                        Collect(childObj, ptr);
                    }
                    else if (value is JsonArray arr)
                    {
                        for (var i = 0; i < arr.Count; i++)
                        {
                            var elemPtr = $"{ptr}/{i}";
                            if (!IsCoveredByNeeds(ptr, needs) && !IsCoveredByNeeds(elemPtr, needs) && !IsRequiredInnerField(elemPtr))
                                seen.Add(elemPtr);
                            if (arr[i] is JsonObject elemObj)
                                Collect(elemObj, elemPtr);
                        }
                    }
                }
            }

            Collect(step.Report, string.Empty);

            foreach (var ptr in seen.OrderBy(p => p, StringComparer.Ordinal))
            {
                yield return new TestCaseData(flow.Flow, step.Stage, ptr)
                    .SetName($"Optional_field__{Slug(flow.Flow)}__{Slug(step.Stage)}__{Slug(ptr.TrimStart('/'))}");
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

    /// <summary>
    /// Capabilities in <c>server-steps.v1.json</c> that change a built-in flow's reachable steps
    /// or settle path under protocol v2: omitting each one produces a distinct observable behaviour.
    /// Other declared capabilities (<c>optional_max_turns</c>, <c>reads_stages</c>, <c>for_each</c>,
    /// <c>calls_and_fill</c>, <c>seats</c>, <c>stage_prompts</c>, and <c>settle_choices</c> on flows
    /// other than <c>desktop-debug</c>) do not change the built-in paths exercised on this engine version.
    /// </summary>
    private static IEnumerable<TestCaseData> MissingRequiredCapabilityCases()
    {
        yield return new TestCaseData(DesktopCyclePolicy.RootWorkflowId, BrainCellCapabilities.FileIssue)
            .SetName("Missing_capability__desktop_issue_cycle__file_issue");
        yield return new TestCaseData(DesktopCodingPolicy.WorkflowId, BrainCellCapabilities.FileIssue)
            .SetName("Missing_capability__desktop_coding__file_issue");
        yield return new TestCaseData(DesktopDebugPolicy.WorkflowId, BrainCellCapabilities.FileIssue)
            .SetName("Missing_capability__desktop_debug__file_issue");
        yield return new TestCaseData(DesktopDebugPolicy.WorkflowId, BrainCellCapabilities.SettleChoices)
            .SetName("Missing_capability__desktop_debug__settle_choices");
    }

    private static IEnumerable<TestCaseData> SettleWithoutAnswerCases()
    {
        foreach (var (flowId, stageId) in StagesNotCoveredYet.OrderBy(x => x.Flow, StringComparer.Ordinal).ThenBy(x => x.Stage, StringComparer.Ordinal))
        {
            yield return new TestCaseData(flowId, stageId)
                .SetName($"Settle_without_answer__{Slug(flowId)}__{Slug(stageId)}");
        }
    }

    private static IEnumerable<TestCaseData> QuestionCoverageCases()
    {
        foreach (var flow in LoadBuiltInFlows())
        {
            yield return new TestCaseData(flow.Flow)
                .SetName($"Questions_on_exercised_paths_match_contract__{Slug(flow.Flow)}");
        }
    }

    private static IEnumerable<TestCaseData> BridgeQuestionCases()
    {
        foreach (var flow in LoadBuiltInFlows())
        {
            if (flow.Questions is null) continue;
            var counts = new Dictionary<(string Stage, string Reason), int>();
            foreach (var q in flow.Questions)
            {
                var key = (q.Stage, q.ReasonCode);
                counts.TryGetValue(key, out var idx);
                counts[key] = idx + 1;
                var suffix = idx == 0 ? string.Empty : $"__v{idx + 1}";
                yield return new TestCaseData(flow.Flow, q.Stage, q.Kind, q.ReasonCode, q.Choices)
                    .SetName($"Bridge_question__{Slug(flow.Flow)}__{Slug(q.Stage)}__{Slug(q.ReasonCode)}{suffix}");
            }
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

    [Test]
    public void Contract_flows_match_engine_registry_and_explicit_exclusions()
    {
        var engineBuiltIn = ElsaBrainCellBridgeService.RootWorkflows.Keys
            .Concat(ElsaBrainCellBridgeService.ChildWorkflows.Keys)
            .Where(id => !BuiltInFlowsOutsideContract.ContainsKey(id))
            .ToHashSet(StringComparer.Ordinal);
        var allContractIds = LoadAllFlowIds().ToHashSet(StringComparer.Ordinal);
        var builtInContractIds = LoadBuiltInFlows().Select(f => f.Flow).ToHashSet(StringComparer.Ordinal);

        allContractIds.Except(builtInContractIds).Should().BeEquivalentTo(ExcludedCatalogFlows.Keys,
            "any flow in server-steps.v1.json not covered by DesktopStepContractTests must be explicitly listed with its reason");

        builtInContractIds.Should().BeEquivalentTo(engineBuiltIn,
            "the built-in flows in server-steps.v1.json must match ElsaBrainCellBridgeService.RootWorkflows/ChildWorkflows minus explicit exclusions");
    }

    [Test]
    public void Expected_missing_outcomes_match_contract_needs_exactly()
    {
        var contractNeeds = LoadBuiltInFlows()
            .SelectMany(f => f.Steps.SelectMany(s => s.Needs.Select(p => (f.Flow, s.Stage, Pointer: p))))
            .ToHashSet();
        var expectedNeeds = ExpectedMissingOutcomes.Keys.ToHashSet();

        contractNeeds.Except(expectedNeeds).Should().BeEmpty(
            "every (flow, stage, pointer) in server-steps.v1.json needs must have an explicit expected outcome");
        expectedNeeds.Except(contractNeeds).Should().BeEmpty(
            "every expected missing-field outcome must still exist in server-steps.v1.json needs");
    }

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
        var at = await ReachStageAsync(flow, stageId, expected.Protocol);

        var stored = await StoredStateAsync(at.ElsaInstanceId);
        stored.Properties[ElsaBrainCellBridgeService.PropProtocolVersion].ToString()
            .Should().Be(expected.Protocol, $"{flowId}/{stageId} effective protocol");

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
        var at = await ReachStageAsync(flow, stageId, expected.Protocol);

        var receipt = ParseReceipt(expected.Report);
        var result = await SubmitReceiptAsync(at, stageId, receipt);
        result.Ok.Should().BeTrue(
            $"{flowId}/{stageId} rejected contract report: {result.StatusCode} {result.Error}");

        AssertMovedOn(flowId, stageId, result.Value!);
        await AssertRecordedOutcomeAsync(flow, stageId, expected.Report, result.Value!);
    }

    [TestCaseSource(nameof(NeedsCases))]
    public async Task Missing_needed_field_produces_expected_outcome(string flowId, string stageId, string pointer)
    {
        var flow = FlowOf(flowId);
        var expected = flow.Steps.Single(s => s.Stage == stageId);
        var expectedOutcome = ExpectedMissingOutcome(flowId, stageId, pointer);

        var at = await ReachStageAsync(flow, stageId, expected.Protocol);
        var mutated = expected.Report.DeepClone().AsObject();
        RemoveJsonPointer(mutated, pointer).Should().BeTrue(
            $"pointer '{pointer}' must exist in contract report for {flowId}/{stageId}");

        var receipt = ParseReceipt(mutated);
        var result = await SubmitReceiptAsync(at, stageId, receipt);
        var label = $"{flowId}/{stageId} without '{pointer}'";

        switch (expectedOutcome.Kind)
        {
            case "refused":
                result.Ok.Should().BeFalse($"{label} expected refusal {expectedOutcome.StatusCode}/{expectedOutcome.ErrorCode}");
                result.StatusCode.Should().Be(expectedOutcome.StatusCode, label);
                result.Error.Should().Be(expectedOutcome.ErrorCode, label);
                break;

            case "stay":
                result.Ok.Should().BeTrue($"{label} should stay on stage, not fail HTTP: {result.StatusCode} {result.Error}");
                result.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>(label)
                    .Which.Step.StageId.Should().Be(stageId, label);
                break;

            case "send_back":
                result.Ok.Should().BeTrue($"{label} should send back to '{expectedOutcome.Target}': {result.StatusCode} {result.Error}");
                result.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>(label)
                    .Which.Step.StageId.Should().Be(expectedOutcome.Target, label);
                break;

            case "fallback":
                result.Ok.Should().BeTrue($"{label} should fall back to '{expectedOutcome.Target}': {result.StatusCode} {result.Error}");
                OutcomeSignature(flowId, result.Value!).Should().Be(expectedOutcome.Target, label);
                break;

            default:
                throw new InvalidOperationException($"Unknown expected outcome kind '{expectedOutcome.Kind}'.");
        }
    }

    [TestCaseSource(nameof(OptionalFieldCases))]
    public async Task Omitting_optional_field_still_moves_on(string flowId, string stageId, string pointer)
    {
        var flow = FlowOf(flowId);
        var expected = flow.Steps.Single(s => s.Stage == stageId);
        var at = await ReachStageAsync(flow, stageId, expected.Protocol);

        var mutated = expected.Report.DeepClone().AsObject();
        RemoveJsonPointer(mutated, pointer).Should().BeTrue(
            $"pointer '{pointer}' must exist in contract report for {flowId}/{stageId}");

        var receipt = ParseReceipt(mutated);
        var result = await SubmitReceiptAsync(at, stageId, receipt);
        result.Ok.Should().BeTrue(
            $"{flowId}/{stageId} without optional '{pointer}' was refused: {result.StatusCode} {result.Error}");

        AssertMovedOn(flowId, stageId, result.Value!, context: $"without optional '{pointer}'");
    }

    [TestCaseSource(nameof(MissingRequiredCapabilityCases))]
    public async Task Omitting_required_capability_changes_flow_behaviour(string flowId, string omittedCapability)
    {
        var flow = FlowOf(flowId);
        var reducedCaps = flow.Capabilities.Where(c => !string.Equals(c, omittedCapability, StringComparison.Ordinal)).ToList();
        reducedCaps.Count.Should().Be(flow.Capabilities.Count - 1, $"{flowId} contract must declare '{omittedCapability}'");

        if (omittedCapability == BrainCellCapabilities.SettleChoices)
        {
            flowId.Should().Be(DesktopDebugPolicy.WorkflowId);

            var teamAt = await ReachTeamSettleAsync(flow, reducedCaps);
            var teamWait = await FailUntilWaitAsync(teamAt, DesktopDebugPolicy.Settle, new StepReceipt { Status = ReceiptStatus.Failed });
            teamWait.StageId.Should().Be(DesktopDebugPolicy.Settle,
                $"without '{omittedCapability}', an exhausted desktop-debug settle stays on settle");
            teamWait.ReasonCode.Should().Be("step_failed");
            teamWait.Options.Select(o => o.Id).Should().Equal(new[] { "retry", "abort" });

            var loopAt = await ReachStuckSettleOrchestratorAsync(flow, reducedCaps);
            var loopWait = await FailUntilWaitAsync(loopAt, DesktopDebugPolicy.SettleOrchestrator, new StepReceipt { Status = ReceiptStatus.Failed });
            loopWait.StageId.Should().Be(DesktopDebugPolicy.SettleOrchestrator);
            loopWait.ReasonCode.Should().Be("step_failed",
                $"without '{omittedCapability}', an exhausted desktop-debug settle_orchestrator asks step_failed");
            loopWait.Options.Select(o => o.Id).Should().Equal(new[] { "retry", "abort" });
            return;
        }

        omittedCapability.Should().Be(BrainCellCapabilities.FileIssue);

        var r = await ReachStuckSettleOrchestratorAsync(flow, reducedCaps);
        r = await NextOkAsync(r, DesktopReviewSettle.OrchestratorStage, new StepReceipt { Status = ReceiptStatus.Succeeded });
        var stuckWait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        r = await RespondOkAsync(r, stuckWait.WaitId, DesktopLoopSettle.ChoiceKnownIssue);

        if (flowId == DesktopCyclePolicy.RootWorkflowId)
        {
            // Without file_issue, desktop-issue-cycle skips file_issue and continues straight to delivery (push).
            StageOf(r).Should().Be(DesktopCyclePolicy.Push,
                $"without '{omittedCapability}', {flowId} should skip file_issue and move to delivery");
        }
        else
        {
            // Without file_issue, desktop-coding and desktop-debug complete directly instead of handing out file_issue.
            r.Decision.Should().BeOfType<InternalCellDecision.Complete>(
                $"without '{omittedCapability}', {flowId} should complete directly instead of handing out file_issue");
        }
    }

    [TestCaseSource(nameof(SettleWithoutAnswerCases))]
    public async Task Settle_without_answer_leads_to_contracted_question(string flowId, string settleStage)
    {
        var flow = FlowOf(flowId);
        var contractQuestions = flow.Questions!.ToHashSet();

        var r = settleStage == DesktopReviewSettle.TeamStage
            ? await ReachTeamSettleAsync(flow)
            : await ReachStuckSettleOrchestratorAsync(flow, flow.Capabilities);

        InternalAwaitHuman? wait = null;
        for (var i = 0; i < 8; i++)
        {
            if (r.Decision is InternalCellDecision.AwaitHuman ah)
            {
                wait = ah.Wait;
                break;
            }
            var curStage = StageOf(r);
            curStage.Should().NotBeNull($"{flowId}/{settleStage} should reach a question without a settle answer");
            r = await NextOkAsync(r, curStage!, new StepReceipt { Status = ReceiptStatus.Succeeded });
        }

        wait.Should().NotBeNull($"{flowId}/{settleStage} without a settle answer must reach a question");
        var actual = ContractQuestion.Create(wait!.StageId, WireKind(wait.Kind), wait.ReasonCode ?? string.Empty, wait.Options.Select(o => o.Id));
        contractQuestions.Should().Contain(actual,
            $"{flowId}/{settleStage} without a settle answer produced question {actual} which must be in server-steps.v1.json");
    }

    [Test]
    public async Task Debug_settle_exhausted_with_settle_choices_leads_to_contracted_questions()
    {
        var flow = FlowOf(DesktopDebugPolicy.WorkflowId);
        flow.Capabilities.Should().Contain(BrainCellCapabilities.SettleChoices);
        var contractQuestions = flow.Questions!.ToHashSet();

        // Team settle exhausted with failed receipts advances to settle_orchestrator, then asks review_settle_person.
        var team = await ReachTeamSettleAsync(flow, flow.Capabilities);
        for (var i = 0; i < 6 && StageOf(team) == DesktopDebugPolicy.Settle; i++)
            team = await NextOkAsync(team, DesktopDebugPolicy.Settle, new StepReceipt { Status = ReceiptStatus.Failed });
        StageOf(team).Should().Be(DesktopDebugPolicy.SettleOrchestrator,
            "with settle_choices, an exhausted desktop-debug settle moves to settle_orchestrator");
        var teamWait = await FailUntilWaitAsync(team, DesktopDebugPolicy.SettleOrchestrator, new StepReceipt { Status = ReceiptStatus.Failed });
        teamWait.StageId.Should().Be(DesktopDebugPolicy.SettleOrchestrator);
        WireKind(teamWait.Kind).Should().Be("escalation");
        teamWait.ReasonCode.Should().Be(DesktopReviewSettle.ReasonPerson);
        teamWait.Options.Select(o => o.Id).Should().Equal(new[]
        {
            DesktopReviewSettle.ChoiceAccept,
            DesktopReviewSettle.ChoiceRevise,
            DesktopReviewSettle.ChoiceEscalate,
        });
        var teamQuestion = ContractQuestion.Create(
            teamWait.StageId, WireKind(teamWait.Kind), teamWait.ReasonCode ?? string.Empty, teamWait.Options.Select(o => o.Id));
        contractQuestions.Should().Contain(teamQuestion,
            $"desktop-debug exhausted team settle question {teamQuestion} must be in server-steps.v1.json");

        // Loop settle_orchestrator exhausted with failed receipts asks the stuck question.
        var loop = await ReachStuckSettleOrchestratorAsync(flow, flow.Capabilities);
        var loopWait = await FailUntilWaitAsync(loop, DesktopDebugPolicy.SettleOrchestrator, new StepReceipt { Status = ReceiptStatus.Failed });
        loopWait.StageId.Should().Be(DesktopDebugPolicy.SettleOrchestrator);
        WireKind(loopWait.Kind).Should().Be("escalation");
        loopWait.ReasonCode.Should().Be(DesktopReviewProgress.StuckReason);
        loopWait.Options.Select(o => o.Id).Should().Equal(new[]
        {
            DesktopLoopSettle.ChoiceRetry,
            DesktopLoopSettle.ChoiceTechDebt,
            DesktopLoopSettle.ChoiceTechDebtFixNext,
            DesktopLoopSettle.ChoiceKnownIssue,
            DesktopLoopSettle.ChoiceKnownIssueFixNext,
            DesktopLoopSettle.ChoiceAbort,
        });
        var loopQuestion = ContractQuestion.Create(
            loopWait.StageId, WireKind(loopWait.Kind), loopWait.ReasonCode ?? string.Empty, loopWait.Options.Select(o => o.Id));
        contractQuestions.Should().Contain(loopQuestion,
            $"desktop-debug exhausted loop settle question {loopQuestion} must be in server-steps.v1.json");
    }

    [TestCaseSource(nameof(FlowCoverageCases))]
    public void Every_engine_execute_stage_is_in_contract(string flowId)
    {
        var flow = FlowOf(flowId);
        var contractStages = flow.Steps.Select(s => s.Stage).ToHashSet(StringComparer.Ordinal);
        var engineStages = DiscoverEngineExecuteStages(flowId, flow.Capabilities, FlowProtocol(flow));

        var missing = engineStages
            .Where(s => !StagesNotCoveredYet.Contains((flowId, s)))
            .Where(s => !contractStages.Contains(s))
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();

        missing.Should().BeEmpty(
            $"engine execute stages for '{flowId}' with capabilities [{string.Join(", ", flow.Capabilities)}] must appear in server-steps.v1.json");

        var staleNotCovered = StagesNotCoveredYet
            .Where(x => x.Flow == flowId && (!engineStages.Contains(x.Stage) || contractStages.Contains(x.Stage)))
            .Select(x => x.Stage)
            .ToList();
        staleNotCovered.Should().BeEmpty(
            $"StagesNotCoveredYet for '{flowId}' should contain only engine stages absent from server-steps.v1.json");
    }

    [TestCaseSource(nameof(QuestionCoverageCases))]
    public void Questions_on_exercised_paths_match_contract(string flowId)
    {
        var flow = FlowOf(flowId);
        flow.Questions.Should().NotBeNull(
            $"'{flowId}' must include a questions array in server-steps.v1.json (empty array when the flow asks no questions)");
        var contractQuestions = flow.Questions!.ToHashSet();
        var engineQuestions = DiscoverEngineQuestions(flowId, flow.Capabilities, FlowProtocol(flow));

        var missingFromContract = engineQuestions
            .Where(q => !contractQuestions.Contains(q))
            .OrderBy(q => q.ToString(), StringComparer.Ordinal)
            .ToList();
        missingFromContract.Should().BeEmpty(
            $"every question the engine asks on the paths exercised for '{flowId}' must appear in server-steps.v1.json");

        var notAskedByThisEngine = contractQuestions
            .Where(q => !engineQuestions.Contains(q))
            .OrderBy(q => q.ToString(), StringComparer.Ordinal)
            .ToList();
        notAskedByThisEngine.Should().BeEmpty(
            $"every question in server-steps.v1.json for '{flowId}' must be asked by this engine version on the paths exercised");
    }

    [TestCaseSource(nameof(BridgeQuestionCases))]
    public async Task Bridge_question_matches_contract(
        string flowId, string stageId, string expectedKind, string expectedReasonCode, string[] expectedChoices)
    {
        var flow = FlowOf(flowId);
        var wait = await TriggerQuestionThroughBridgeAsync(flow, stageId, expectedKind, expectedReasonCode, expectedChoices);

        wait.StageId.Should().Be(stageId, $"{flowId} wait stage");
        WireKind(wait.Kind).Should().Be(expectedKind, $"{flowId}/{stageId}/{expectedReasonCode} wait kind");
        wait.ReasonCode.Should().Be(expectedReasonCode, $"{flowId}/{stageId} wait reason_code");
        wait.Options.Select(o => o.Id).Should().Equal(expectedChoices,
            $"{flowId}/{stageId}/{expectedReasonCode} wait choices in exact order");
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

        var r = await StartAsync(flow, labels: labels);
        r = await NextOkAsync(r, DesktopCyclePolicy.Plan, ReportFor(flow, DesktopCyclePolicy.Plan));
        var spawned = r.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>(
            $"{parentFlowId}/{parentStage} should spawn {childFlowId}").Subject.Body;

        spawned.StageId.Should().Be(parentStage);
        spawned.Children.Should().NotBeEmpty();
        spawned.Children.Should().OnlyContain(c => c.WorkflowId == childFlowId && c.Step.StageId == beginsAt);
    }

    // ── Expected missing-field outcomes (K2 / N2: exact 1-to-1 map with server-steps.v1.json needs) ──

    private static readonly IReadOnlyDictionary<(string Flow, string Stage, string Pointer), MissingOutcome> ExpectedMissingOutcomes =
        new Dictionary<(string Flow, string Stage, string Pointer), MissingOutcome>
        {
            // desktop-requirements (3)
            [(DesktopRequirementsPolicy.WorkflowId, DesktopRequirementsPolicy.Assess, "/requirements/verdict")] = MissingOutcome.StayOnStage,
            [(DesktopRequirementsPolicy.WorkflowId, DesktopRequirementsPolicy.Ask, "/requirements/questions")] = MissingOutcome.FallbackTo("execute:write"),
            [(DesktopRequirementsPolicy.WorkflowId, DesktopRequirementsPolicy.Write, "/documents/0")] = MissingOutcome.StayOnStage,

            // desktop-triage (10)
            [(DesktopTriagePolicy.WorkflowId, DesktopTriagePolicy.Score, "/triage/clarity")] = MissingOutcome.StayOnStage,
            [(DesktopTriagePolicy.WorkflowId, DesktopTriagePolicy.Draft, "/triage/priority")] = MissingOutcome.StayOnStage,
            [(DesktopTriagePolicy.WorkflowId, DesktopTriagePolicy.Draft, "/triage/automation")] = MissingOutcome.StayOnStage,
            [(DesktopTriagePolicy.WorkflowId, DesktopTriagePolicy.Draft, "/triage/kind")] = MissingOutcome.StayOnStage,
            [(DesktopTriagePolicy.WorkflowId, "decision.review.developer", "/review_approved")] = MissingOutcome.StayOnStage,
            [(DesktopTriagePolicy.WorkflowId, "decision.review.tester", "/review_approved")] = MissingOutcome.StayOnStage,
            [(DesktopTriagePolicy.WorkflowId, "decision.review.security", "/review_approved")] = MissingOutcome.StayOnStage,
            [(DesktopTriagePolicy.WorkflowId, "decision.review.devops", "/review_approved")] = MissingOutcome.StayOnStage,
            [(DesktopTriagePolicy.WorkflowId, DesktopTriagePolicy.Decompose, "/triage/child_count")] = MissingOutcome.FallbackTo("execute:labels.write:ok"),
            [(DesktopTriagePolicy.WorkflowId, DesktopTriagePolicy.CreateChildren, "/triage/child_count")] = MissingOutcome.FallbackTo("execute:labels.write:error"),

            // desktop-issue-cycle (3)
            [(DesktopCyclePolicy.RootWorkflowId, DesktopCyclePolicy.Verify, "/tests_passed")] = MissingOutcome.SendBackTo(DesktopCyclePolicy.Repair),
            [(DesktopCyclePolicy.RootWorkflowId, DesktopCyclePolicy.Verify, "/lint_passed")] = MissingOutcome.SendBackTo(DesktopCyclePolicy.Repair),
            [(DesktopCyclePolicy.RootWorkflowId, DesktopCyclePolicy.Review, "/review_approved")] = MissingOutcome.SendBackTo(DesktopCyclePolicy.Implement),

            // desktop-subtask (2)
            [(DesktopCyclePolicy.ChildWorkflowId, DesktopCyclePolicy.Verify, "/tests_passed")] = MissingOutcome.SendBackTo(DesktopCyclePolicy.Repair),
            [(DesktopCyclePolicy.ChildWorkflowId, DesktopCyclePolicy.Verify, "/lint_passed")] = MissingOutcome.SendBackTo(DesktopCyclePolicy.Repair),

            // desktop-coding (40)
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Design, "/coding/checks/0")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Design, "/coding/checks/1")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Design, "/coding/checks/2")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Design, "/coding/checks/3")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Design, "/coding/checks/4")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Red, "/documents/0")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Red, "/coding/checks/0")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Red, "/coding/checks/1")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Red, "/coding/checks/2")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Red, "/coding/checks/3")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Red, "/coding/checks/4")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Red, "/coding/tests_written")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Red, "/coding/tests_failed")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Red, "/coding/fail_reason")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Red, "/coding/red_tests_sha256")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Green, "/tests_passed")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Green, "/coding/checks/0")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Green, "/coding/checks/1")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Green, "/coding/red_tests_sha256")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.RedReview, "/review_approved")] = MissingOutcome.SendBackTo(DesktopCodingPolicy.Green),
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Refactor, "/tests_passed")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Refactor, "/coding/checks/0")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Refactor, "/coding/red_tests_sha256")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Verify, "/tests_passed")] = MissingOutcome.SendBackTo(DesktopCodingPolicy.Green),
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Verify, "/lint_passed")] = MissingOutcome.SendBackTo(DesktopCodingPolicy.Green),
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Verify, "/coding/checks/0")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Verify, "/coding/checks/1")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Verify, "/coding/checks/2")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Verify, "/coding/checks/3")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Verify, "/coding/checks/4")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Verify, "/coding/checks/5")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.Verify, "/coding/checks/6")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.SelfReview, "/review_approved")] = MissingOutcome.SendBackTo(DesktopCodingPolicy.Green),
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.SelfReview, "/coding/checks/0")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.SelfReview, "/coding/checks/1")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.SelfReview, "/coding/checks/2")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.SelfReview, "/coding/checks/3")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.SelfReview, "/coding/checks/4")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.SelfReview, "/coding/checks/5")] = MissingOutcome.StayOnStage,
            [(DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.SelfReview, "/coding/checks/6")] = MissingOutcome.StayOnStage,

            // desktop-debug (45)
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Intake, "/documents/0")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Intake, "/debug/verdict")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Intake, "/debug/environment")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Gather, "/documents/0")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Gather, "/debug/checks/0")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Gather, "/debug/checks/1")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Gather, "/debug/checks/2")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Gather, "/debug/checks/3")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Gather, "/debug/checks/4")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Gather, "/debug/evidence")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Instrument, "/documents/0")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Instrument, "/debug/checks/0")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Instrument, "/debug/checks/1")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Instrument, "/debug/instrumentation_added")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Reproduce, "/documents/0")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Reproduce, "/debug/checks/0")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Reproduce, "/debug/reproduced")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Hypothesize, "/documents/0")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Hypothesize, "/debug/hypotheses")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Experiment, "/documents/0")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Experiment, "/debug/instrumentation_added")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Experiment, "/debug/results")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.RootCauseStage, "/documents/0")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.RootCauseStage, "/debug/sections")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.RootCauseReview, "/review_approved")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Fix, "/documents/0")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Fix, "/documents/1")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Fix, "/tests_passed")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Fix, "/debug/checks/0")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Fix, "/debug/checks/1")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Fix, "/debug/checks/2")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Fix, "/debug/checks/3")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Fix, "/debug/checks/4")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Fix, "/debug/repro_passed")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Fix, "/debug/instrumentation")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Verify, "/documents/0")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Verify, "/tests_passed")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Verify, "/debug/checks/0")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Verify, "/debug/checks/1")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Verify, "/debug/checks/2")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Verify, "/debug/checks/3")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Verify, "/debug/repro_passed")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Verify, "/debug/matches_root_cause")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Verify, "/debug/masking")] = MissingOutcome.StayOnStage,
            [(DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Review, "/review_approved")] = MissingOutcome.StayOnStage,
        };

    private static MissingOutcome ExpectedMissingOutcome(string flowId, string stageId, string pointer)
        => ExpectedMissingOutcomes.TryGetValue((flowId, stageId, pointer), out var outcome)
            ? outcome
            : throw new InvalidOperationException($"Unclassified needs pointer '{pointer}' for {flowId}/{stageId}; add an explicit expected outcome.");

    private static string FlowProtocol(ContractFlow flow)
    {
        var protocols = flow.Steps.Select(s => s.Protocol).Distinct(StringComparer.Ordinal).ToList();
        protocols.Should().ContainSingle($"{flow.Flow} contract steps should declare a single protocol version");
        return protocols[0];
    }

    // ── Assertions ──────────────────────────────────────────────────────

    private static void AssertCallMatches(string flowId, string stageId, int index, JsonObject actual, JsonObject expected)
    {
        var ctx = $"{flowId}/{stageId} call[{index}]";
        var actualType = actual["type"]?.GetValue<string>();
        var expectedType = expected["type"]?.GetValue<string>();
        actualType.Should().Be(expectedType, $"{ctx} type");

        var normActual = NormalizeCall(actual, ctx);
        var normExpected = NormalizeCall(expected, ctx);

        JsonNode.DeepEquals(normActual, normExpected).Should().BeTrue(
            $"{ctx} mismatch:\n  actual:   {actual.ToJsonString()}\n  expected: {expected.ToJsonString()}");
    }

    private static JsonObject NormalizeCall(JsonObject call, string ctx)
    {
        var copy = call.DeepClone().AsObject();
        var type = copy["type"]?.GetValue<string>() ?? string.Empty;
        if (!VariableCallFields.TryGetValue(type, out var variableFields))
            return copy;

        foreach (var field in variableFields)
        {
            if (!copy.ContainsKey(field)) continue;
            if (copy[field] is JsonArray arr)
            {
                arr.Count.Should().BeGreaterThan(0, $"{ctx}.{field} should be non-empty");
                arr.Should().OnlyContain(item => item is JsonValue && !string.IsNullOrWhiteSpace(item.GetValue<string>()),
                    $"{ctx}.{field} entries should be non-empty strings");
                copy[field] = new JsonArray("<normalized>");
            }
            else
            {
                copy[field]?.GetValue<string>().Should().NotBeNullOrWhiteSpace($"{ctx}.{field}");
                copy[field] = "<normalized>";
            }
        }
        return copy;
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

    /// <summary>
    /// Verifies recorded outcomes for steps whose receipt can be accepted as invalid or fall back while
    /// the flow still moves on (e.g. <c>file_issue</c> recording <c>not_filed (invalid_receipt)</c>,
    /// action outcomes, or split/ask fallbacks).
    /// </summary>
    private async Task AssertRecordedOutcomeAsync(
        ContractFlow flow, string stageId, JsonObject expectedReport, InternalCellDirectiveResponse response)
    {
        var label = $"{flow.Flow}/{stageId}";
        var events = await EventsAsync(response.ElsaInstanceId);

        if (expectedReport["action_outcome"]?.GetValue<string>() is { } expectedActionOutcome)
        {
            if (StepsWithoutAttributedActionOutcome.ContainsKey((flow.Flow, stageId)))
            {
                events.Should().NotContain(
                    e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.StageId == stageId,
                    $"{label} is listed in StepsWithoutAttributedActionOutcome; remove it if the step now records action.outcome");
            }
            else
            {
                events.Should().Contain(
                    e => e.Kind == DesktopRunEventKinds.ActionOutcome
                         && e.StageId == stageId
                         && e.ActionOutcome == expectedActionOutcome,
                    $"{label} full report must record action_outcome '{expectedActionOutcome}'");
            }
        }

        if (stageId == DesktopFileIssue.Stage)
        {
            var expectedFiled = expectedReport["filed_issue"]!.AsObject();
            var expectedNumber = expectedFiled["number"]!.GetValue<long>();
            var expectedDocLocation = expectedFiled["doc_location"]!.GetValue<string>();
            var expectedReused = expectedFiled["reused"]!.GetValue<bool>();

            events.Should().Contain(e => e.Kind == DesktopFileIssue.FiledLedgerKind,
                $"{label} full report must record a filed deferral");
            events.Should().NotContain(e => e.Kind == DesktopFileIssue.NotFiledLedgerKind,
                $"{label} full report must not be recorded as not_filed");

            DeferralResult? deferral;
            if (flow.Flow == DesktopCyclePolicy.RootWorkflowId)
            {
                StageOf(response).Should().Be(DesktopCyclePolicy.Push, $"{label} should proceed to push");
                var delivery = response;
                delivery = await NextOkAsync(delivery, DesktopCyclePolicy.Push, ReportFor(flow, DesktopCyclePolicy.Push));
                delivery = await NextOkAsync(delivery, DesktopCyclePolicy.OpenPr, ReportFor(flow, DesktopCyclePolicy.OpenPr));
                delivery = await NextOkAsync(delivery, DesktopCyclePolicy.Merge, ReportFor(flow, DesktopCyclePolicy.Merge));
                deferral = delivery.Decision.Should().BeOfType<InternalCellDecision.Complete>(
                    $"{label} delivery should complete with the recorded deferral").Subject.Body!.Deferral;
            }
            else
            {
                deferral = response.Decision.Should().BeOfType<InternalCellDecision.Complete>(
                    $"{label} should complete with the recorded deferral").Subject.Body!.Deferral;
            }

            deferral.Should().NotBeNull($"{label} completion must carry a deferral");
            deferral!.Filed.Should().BeTrue($"{label} full report must be filed, not '{deferral.NotFiledReason}'");
            deferral.NotFiledReason.Should().BeNull(label);
            deferral.IssueNumber.Should().Be(expectedNumber, $"{label} filed issue number");
            deferral.DocLocation.Should().Be(expectedDocLocation, $"{label} filed doc_location");
            deferral.Reused.Should().Be(expectedReused, $"{label} filed reused flag");
            return;
        }

        switch (flow.Flow, stageId)
        {
            case (DesktopCyclePolicy.RootWorkflowId, DesktopCyclePolicy.Sync):
                StageOf(response).Should().Be(DesktopCyclePolicy.Review, $"{label} full report must advance to review, not loop back to verify");
                break;
            case (DesktopCyclePolicy.RootWorkflowId, DesktopCyclePolicy.Push):
                StageOf(response).Should().Be(DesktopCyclePolicy.OpenPr, $"{label} full report must advance to open_pull_request, not fall back to merge");
                break;
            case (DesktopCyclePolicy.RootWorkflowId, DesktopCyclePolicy.OpenPr):
                StageOf(response).Should().Be(DesktopCyclePolicy.Merge, $"{label} full report must advance to merge");
                break;
            case (DesktopCyclePolicy.RootWorkflowId, DesktopCyclePolicy.Merge):
                response.Decision.Should().BeOfType<InternalCellDecision.Complete>($"{label} full report must complete, not end not_delivered");
                break;
            case (DesktopTriagePolicy.WorkflowId, DesktopTriagePolicy.Decompose):
                StageOf(response).Should().Be(DesktopTriagePolicy.CreateChildren, $"{label} full report must advance to split.create, not cancel the split");
                break;
            case (DesktopRequirementsPolicy.WorkflowId, DesktopRequirementsPolicy.Ask):
                response.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>(label)
                    .Which.Wait.ReasonCode.Should().Be(DesktopRequirementsPolicy.ReasonQuestions, $"{label} full report must ask clarifying questions, not fall back to write");
                break;
            case (DesktopRequirementsPolicy.WorkflowId, DesktopRequirementsPolicy.Write):
                response.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>(label)
                    .Which.Wait.Kind.Should().Be(HumanWaitKind.PlanDecision, $"{label} full report must ask for plan decision");
                break;
        }
    }

    private static string OutcomeSignature(string flowId, InternalCellDirectiveResponse response) => response.Decision switch
    {
        InternalCellDecision.Complete => "complete",
        InternalCellDecision.SpawnSubWorkflows s => $"spawn:{s.Body.StageId}",
        InternalCellDecision.AwaitHuman w => $"await:{w.Wait.StageId}:{WireKind(w.Wait.Kind)}:{w.Wait.ReasonCode}",
        InternalCellDecision.Execute e when flowId == DesktopTriagePolicy.WorkflowId && e.Step.StageId == DesktopTriagePolicy.WriteLabels
            => $"execute:{e.Step.StageId}:{(e.Step.Brief.Contains("tamma:error", StringComparison.Ordinal) ? "error" : "ok")}",
        InternalCellDecision.Execute e => $"execute:{e.Step.StageId}",
        var d => d.GetType().Name,
    };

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

    // ── Engine stage discovery (K5 / N4 / N5: no silent InvalidOperationException, contract protocol) ──

    private static HashSet<string> DiscoverEngineExecuteStages(string flowId, IReadOnlyList<string> capabilities, string protocolVersion)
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
                var init = DesktopRequirementsPolicy.Initial(protocolVersion: protocolVersion);
                foreach (var c in PolicyStringConstants(typeof(DesktopRequirementsPolicy)))
                {
                    if (NonProbedStages.ContainsKey((flowId, c))) continue;
                    if (AcceptsStep(() => DesktopRequirementsPolicy.StepFor(init with { Stage = c }), c))
                        stages.Add(c);
                }
                break;
            }

            case DesktopTriagePolicy.WorkflowId:
            {
                var init = DesktopTriagePolicy.Initial(issueJson, protocolVersion);
                var candidates = PolicyStringConstants(typeof(DesktopTriagePolicy)).ToHashSet(StringComparer.Ordinal);
                for (var i = 0; i < 16; i++)
                {
                    try { candidates.Add(DesktopTriagePolicy.ReviewStage(i, v3: init.IsV3)); } catch (IndexOutOfRangeException) { break; }
                }
                for (var i = 0; i < 16; i++)
                {
                    try { candidates.Add(DesktopTriagePolicy.SplitReviewStage(i)); } catch (IndexOutOfRangeException) { break; }
                }
                foreach (var c in candidates)
                {
                    if (NonProbedStages.ContainsKey((flowId, c))) continue;
                    if (AcceptsTriageStep(init, c))
                        stages.Add(c);
                }
                break;
            }

            case DesktopCyclePolicy.RootWorkflowId:
            {
                var init = DesktopCyclePolicy.Initial(
                    issueJson, isChild: false, protocolVersion: protocolVersion,
                    acceptanceSupported: hasAcceptance, fileIssueSupported: hasFileIssue);
                var candidates = PolicyStringConstants(typeof(DesktopCyclePolicy))
                    .Concat(SharedPolicyStages());
                foreach (var c in candidates)
                {
                    if (NonProbedStages.ContainsKey((flowId, c))) continue;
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
                    issueJson, isChild: true, protocolVersion: protocolVersion,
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
                    issueJson, isChild: false, protocolVersion: protocolVersion,
                    fileIssueSupported: hasFileIssue, refusalDisputeSupported: hasRefusalDispute);
                var candidates = PolicyStringConstants(typeof(DesktopCodingPolicy))
                    .Concat(SharedPolicyStages());
                foreach (var c in candidates)
                {
                    if (NonProbedStages.ContainsKey((flowId, c))) continue;
                    if (c == DesktopCodingPolicy.FileIssue && !hasFileIssue) continue;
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
                    protocolVersion: protocolVersion, fileIssueSupported: hasFileIssue);
                var candidates = PolicyStringConstants(typeof(DesktopDebugPolicy))
                    .Concat(SharedPolicyStages());
                foreach (var c in candidates)
                {
                    if (NonProbedStages.ContainsKey((flowId, c))) continue;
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

    // ── Bridge question scenarios (K3 / N1: every contract question through the real bridge) ──

    private async Task<InternalAwaitHuman> TriggerQuestionThroughBridgeAsync(
        ContractFlow flow, string stageId, string expectedKind, string reasonCode, string[] expectedChoices)
        => flow.Flow switch
        {
            DesktopRequirementsPolicy.WorkflowId => await TriggerRequirementsQuestionAsync(flow, stageId, reasonCode),
            DesktopTriagePolicy.WorkflowId => await TriggerTriageQuestionAsync(flow, stageId, reasonCode),
            DesktopCyclePolicy.RootWorkflowId => await TriggerCycleQuestionAsync(flow, stageId, reasonCode),
            DesktopCodingPolicy.WorkflowId => await TriggerCodingQuestionAsync(flow, stageId, reasonCode, expectedChoices),
            DesktopDebugPolicy.WorkflowId => await TriggerDebugQuestionAsync(flow, stageId, reasonCode, expectedChoices),
            _ => throw new InvalidOperationException($"No bridge question driver for '{flow.Flow}'."),
        };

    private async Task<InternalAwaitHuman> TriggerRequirementsQuestionAsync(ContractFlow flow, string stageId, string reasonCode)
    {
        if (stageId == DesktopRequirementsPolicy.Approve && reasonCode == "requirements_review")
        {
            var atWrite = await ReachRequirementsAsync(flow, DesktopRequirementsPolicy.Write);
            return ExpectWait(await NextOkAsync(atWrite, DesktopRequirementsPolicy.Write, ReportFor(flow, DesktopRequirementsPolicy.Write)));
        }
        var at = await ReachRequirementsAsync(flow, stageId);
        return reasonCode switch
        {
            "clarifying_questions" => ExpectWait(await NextOkAsync(at, stageId, ReportFor(flow, stageId))),
            "blocked" => ExpectWait(await NextOkAsync(at, stageId, new StepReceipt { Status = ReceiptStatus.Blocked })),
            "step_failed" => await FailUntilWaitAsync(at, stageId, new StepReceipt { Status = ReceiptStatus.Failed }),
            "same_result_after_answer" => await SameResultAfterRetryAsync(at, stageId, new StepReceipt { Status = ReceiptStatus.Failed }),
            _ => throw new InvalidOperationException($"Unsupported desktop-requirements question {stageId}/{reasonCode}."),
        };
    }

    private async Task<InternalAwaitHuman> TriggerTriageQuestionAsync(ContractFlow flow, string stageId, string reasonCode)
    {
        var at = await ReachTriageAsync(flow, stageId);
        return reasonCode switch
        {
            "clarifying_questions" => ExpectWait(await NextOkAsync(at, stageId, ReportFor(flow, stageId))),
            "step_failed" => await FailUntilWaitAsync(at, stageId, new StepReceipt { Status = ReceiptStatus.Failed }),
            "same_result_after_answer" => await SameResultAfterRetryAsync(at, stageId, new StepReceipt { Status = ReceiptStatus.Failed }),
            _ => throw new InvalidOperationException($"Unsupported desktop-triage question {stageId}/{reasonCode}."),
        };
    }

    private async Task<InternalAwaitHuman> TriggerCycleQuestionAsync(ContractFlow flow, string stageId, string reasonCode)
    {
        switch (reasonCode)
        {
            case "plan_decision_required":
            {
                var r = await StartAsync(flow, labels: new List<string> { "tamma:chore", "plan-approval" });
                return ExpectWait(await NextOkAsync(r, DesktopCyclePolicy.Plan, ReportFor(flow, DesktopCyclePolicy.Plan)));
            }
            case "child_escalated":
            {
                var parent = await StartAsync(flow, labels: new List<string> { "tamma:feature" });
                parent = await NextOkAsync(parent, DesktopCyclePolicy.Plan, ReportFor(flow, DesktopCyclePolicy.Plan));
                var child = parent.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
                var childAt = ChildDirective(child, parent);
                var childDone = await NextOkAsync(childAt, DesktopCodingPolicy.Design, new StepReceipt { Status = ReceiptStatus.Blocked });
                childDone.Decision.Should().BeOfType<InternalCellDecision.Escalate>();
                var fanIn = await FanInAsync(parent, child, ChildOutcome.Escalated, new StepReceipt { Status = ReceiptStatus.Succeeded });
                return ExpectWait(fanIn);
            }
            case "child_not_completed":
            {
                var parent = await StartAsync(flow, labels: new List<string> { "tamma:feature" });
                for (var attempt = 0; attempt < 16; attempt++)
                {
                    if (parent.Decision is InternalCellDecision.AwaitHuman ah)
                        return ah.Wait;
                    if (parent.Decision is InternalCellDecision.Execute ex && ex.Step.StageId == DesktopCyclePolicy.Plan)
                    {
                        parent = await NextOkAsync(parent, DesktopCyclePolicy.Plan, ReportFor(flow, DesktopCyclePolicy.Plan));
                        continue;
                    }
                    var child = parent.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
                    await RunCodingChildToCompleteAsync(child, parent);
                    parent = await FanInAsync(parent, child, ChildOutcome.Completed, new StepReceipt { Status = ReceiptStatus.Failed });
                }
                throw new InvalidOperationException("Could not reach desktop-issue-cycle child_not_completed wait.");
            }
            case DesktopReviewProgress.StuckReason:
            {
                var atSettle = await ReachStuckSettleOrchestratorAsync(flow, flow.Capabilities);
                return ExpectWait(await NextOkAsync(atSettle, DesktopCyclePolicy.SettleOrchestrator, new StepReceipt { Status = ReceiptStatus.Succeeded }));
            }
            case DesktopReviewProgress.RoundCapReason:
            {
                var atSettle = await ReachCycleRoundCapSettleOrchestratorAsync(flow);
                return ExpectWait(await NextOkAsync(atSettle, DesktopCyclePolicy.SettleOrchestrator, new StepReceipt { Status = ReceiptStatus.Succeeded }));
            }
        }

        var at = await ReachIssueCycleAsync(flow, stageId);
        return reasonCode switch
        {
            "blocked" => ExpectWait(await NextOkAsync(at, stageId, new StepReceipt { Status = ReceiptStatus.Blocked })),
            "action_approval_required" => ExpectWait(await NextOkAsync(at, stageId, new StepReceipt { Status = ReceiptStatus.Blocked, ActionOutcome = ActionOutcome.NeedsApproval })),
            "action_denied" => ExpectWait(await NextOkAsync(at, stageId, new StepReceipt { Status = ReceiptStatus.Blocked, ActionOutcome = ActionOutcome.Denied })),
            "step_failed" => await FailCycleUntilWaitAsync(flow, at, stageId, new StepReceipt { Status = ReceiptStatus.Failed }),
            "retries_exhausted" => await FailCycleUntilWaitAsync(flow, at, stageId, new StepReceipt { Status = ReceiptStatus.NeedsRevision }),
            "unverified_change" => await FailCycleUntilWaitAsync(flow, at, stageId, new StepReceipt { Status = ReceiptStatus.NeedsRevision }),
            "same_result_after_answer" => await SameResultCycleAsync(flow, at, stageId),
            _ => throw new InvalidOperationException($"Unsupported desktop-issue-cycle question {stageId}/{reasonCode}."),
        };
    }

    private async Task<InternalAwaitHuman> TriggerCodingQuestionAsync(
        ContractFlow flow, string stageId, string reasonCode, string[] expectedChoices)
    {
        switch (reasonCode)
        {
            case "needs_debug":
            {
                var r = await ReachCodingAsync(flow, DesktopCodingPolicy.Green);
                for (var i = 0; i < 12; i++)
                {
                    if (r.Decision is InternalCellDecision.AwaitHuman ah) return ah.Wait;
                    var cur = StageOf(r)!;
                    r = cur == DesktopCodingPolicy.Green
                        ? await NextOkAsync(r, cur, new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = false })
                        : await NextOkAsync(r, cur, ReportFor(flow, cur));
                }
                throw new InvalidOperationException("Could not reach desktop-coding needs_debug.");
            }
            case "red_tests_edited":
            {
                var r = await ReachCodingAsync(flow, DesktopCodingPolicy.RedReview);
                return ExpectWait(await NextOkAsync(r, DesktopCodingPolicy.RedReview, new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    ReviewApproved = false,
                    Coding = new CodingReceipt { RedChangeRepeat = DesktopCodingPolicy.RedChangeCriterionBacked },
                }));
            }
            case DesktopReviewSettle.ReasonPerson:
            {
                var r = await ReachTeamSettleAsync(flow);
                var wait1 = await ExhaustSettleToWaitAsync(r);
                if (expectedChoices.Length == 3) return wait1;
                r = await RespondOkAsync(
                    new InternalCellDirectiveResponse
                    {
                        ElsaInstanceId = _lastInstanceId,
                        BookmarkToken = _lastBookmarkToken ?? string.Empty,
                        WorkflowVersion = "x",
                        PackVersion = "x",
                        Decision = new InternalCellDecision.AwaitHuman(wait1),
                    },
                    wait1.WaitId, DesktopReviewSettle.ChoiceRevise);
                // Re-trigger red_review cap once more to spend the extra round.
                r = await TriggerCodingRedReviewCapFromGreenAsync(flow, r);
                return await ExhaustSettleToWaitAsync(r);
            }
            case DesktopReviewProgress.StuckReason:
            {
                var r = await ReachStuckSettleOrchestratorAsync(flow, flow.Capabilities);
                return ExpectWait(await NextOkAsync(r, DesktopCodingPolicy.SettleOrchestrator, new StepReceipt { Status = ReceiptStatus.Succeeded }));
            }
            case DesktopReviewProgress.RoundCapReason:
            {
                var r = await ReachCodingRoundCapSettleOrchestratorAsync(flow);
                return ExpectWait(await NextOkAsync(r, DesktopCodingPolicy.SettleOrchestrator, new StepReceipt { Status = ReceiptStatus.Succeeded }));
            }
        }

        var at = stageId switch
        {
            DesktopCodingPolicy.Settle => await ReachTeamSettleAsync(flow),
            DesktopCodingPolicy.SettleOrchestrator => await ReachStuckSettleOrchestratorAsync(flow, flow.Capabilities),
            _ => await ReachCodingAsync(flow, stageId),
        };
        return reasonCode switch
        {
            "blocked" => ExpectWait(await NextOkAsync(at, stageId, new StepReceipt { Status = ReceiptStatus.Blocked })),
            "action_needs_approval" => ExpectWait(await NextOkAsync(at, stageId, new StepReceipt { Status = ReceiptStatus.Blocked, ActionOutcome = ActionOutcome.NeedsApproval })),
            "action_denied" => ExpectWait(await NextOkAsync(at, stageId, new StepReceipt { Status = ReceiptStatus.Blocked, ActionOutcome = ActionOutcome.Denied })),
            "action_approval_required" => ExpectWait(await NextOkAsync(at, stageId, new StepReceipt { Status = ReceiptStatus.Blocked, ActionOutcome = ActionOutcome.NeedsApproval })),
            "retries_exhausted" => await FailCodingStageUntilWaitAsync(flow, at, stageId),
            "same_result_after_answer" => await SameResultCodingStageAsync(flow, at, stageId),
            _ => throw new InvalidOperationException($"Unsupported desktop-coding question {stageId}/{reasonCode}."),
        };
    }

    private async Task<InternalAwaitHuman> TriggerDebugQuestionAsync(ContractFlow flow, string stageId, string reasonCode, string[] expectedChoices)
    {
        switch (reasonCode)
        {
            case DesktopReviewSettle.ReasonPerson:
            {
                var r = await ReachTeamSettleAsync(flow);
                r = await NextOkAsync(r, DesktopDebugPolicy.Settle, new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Settle = new SettleReceipt { Votes = new List<SettleVoteReceipt>() },
                });
                var resp1 = await NextOkAsync(r, DesktopDebugPolicy.SettleOrchestrator, new StepReceipt { Status = ReceiptStatus.Succeeded });
                var wait1 = ExpectWait(resp1);
                if (expectedChoices.Length == 3) return wait1;

                r = await RespondOkAsync(resp1, wait1.WaitId, DesktopReviewSettle.ChoiceRevise);
                r = await NextOkAsync(r, DesktopDebugPolicy.Hypothesize, ReportFor(flow, DesktopDebugPolicy.Hypothesize));
                r = await NextOkAsync(r, DesktopDebugPolicy.Experiment, ReportFor(flow, DesktopDebugPolicy.Experiment));
                r = await NextOkAsync(r, DesktopDebugPolicy.RootCauseStage, ReportFor(flow, DesktopDebugPolicy.RootCauseStage));
                r = await NextOkAsync(r, DesktopDebugPolicy.RootCauseReview, new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    ReviewApproved = false,
                    ReviewIssues = new() { new ReviewIssueRef { Id = "rc1", Severity = "minor", Category = "style" } },
                });
                r = await NextOkAsync(r, DesktopDebugPolicy.Settle, new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Settle = new SettleReceipt { Votes = new List<SettleVoteReceipt>() },
                });
                return ExpectWait(await NextOkAsync(r, DesktopDebugPolicy.SettleOrchestrator, new StepReceipt { Status = ReceiptStatus.Succeeded }));
            }
            case "clarifying_questions":
            {
                var r = await StartAsync(flow);
                return ExpectWait(await NextOkAsync(r, DesktopDebugPolicy.Intake, new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10 } },
                    Debug = new DebugReceipt
                    {
                        Verdict = DesktopDebugPolicy.VerdictClarify,
                        Environment = DesktopDebugPolicy.EnvLocal,
                        Questions = new() { new WaitQuestion { Text = "Which environment?" } },
                    },
                }));
            }
            case "not_reproduced":
            {
                var r = await ReachDebugAsync(flow, DesktopDebugPolicy.Reproduce);
                var notRepro = new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10 } },
                    Debug = new DebugReceipt
                    {
                        Checks = new() { new DebugCheck { Check = "repro", Status = DesktopDebugPolicy.CheckDone, Commands = 1 } },
                        Reproduced = false,
                    },
                };
                return await FailUntilWaitAsync(r, DesktopDebugPolicy.Reproduce, notRepro);
            }
            case "no_root_cause":
            {
                var r = await ReachDebugAsync(flow, DesktopDebugPolicy.Hypothesize);
                var emptyHyp = new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10 } },
                    Debug = new DebugReceipt { Hypotheses = new() },
                };
                return await FailUntilWaitAsync(r, DesktopDebugPolicy.Hypothesize, emptyHyp);
            }
            case "fix_rejected" or "fix_masks_symptom":
            {
                var r = await ReachDebugAsync(flow, DesktopDebugPolicy.Verify);
                var verifyChecks = DesktopDebugPolicy.RequiredChecks[DesktopDebugPolicy.Verify].Report
                    .Select(c => new DebugCheck { Check = c, Status = DesktopDebugPolicy.CheckDone, Commands = 1 }).ToList();
                var rejectReceipt = reasonCode == "fix_masks_symptom"
                    ? new StepReceipt
                    {
                        Status = ReceiptStatus.Succeeded,
                        Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10 } },
                        TestsPassed = true,
                        Debug = new DebugReceipt { Checks = verifyChecks, ReproPassed = true, MatchesRootCause = true, Masking = new() { "catch_all" } },
                    }
                    : new StepReceipt
                    {
                        Status = ReceiptStatus.Succeeded,
                        Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10 } },
                        TestsPassed = false,
                        Debug = new DebugReceipt { Checks = verifyChecks, ReproPassed = true, MatchesRootCause = true, Masking = new() },
                    };
                for (var i = 0; i < 30; i++)
                {
                    if (r.Decision is InternalCellDecision.AwaitHuman ah) return ah.Wait;
                    var cur = StageOf(r)!;
                    r = cur == DesktopDebugPolicy.Verify
                        ? await NextOkAsync(r, cur, rejectReceipt)
                        : await NextOkAsync(r, cur, ReportFor(flow, cur));
                }
                throw new InvalidOperationException($"Could not reach desktop-debug {reasonCode}.");
            }
            case DesktopReviewProgress.StuckReason:
            {
                var r = await ReachStuckSettleOrchestratorAsync(flow, flow.Capabilities);
                return ExpectWait(await NextOkAsync(r, DesktopDebugPolicy.SettleOrchestrator, new StepReceipt { Status = ReceiptStatus.Succeeded }));
            }
            case DesktopReviewProgress.RoundCapReason:
            {
                var r = await ReachDebugRoundCapSettleOrchestratorAsync(flow);
                return ExpectWait(await NextOkAsync(r, DesktopDebugPolicy.SettleOrchestrator, new StepReceipt { Status = ReceiptStatus.Succeeded }));
            }
        }

        // Clients without settle_choices receive step_failed / evidence_missing / same_result_after_answer
        // waits on settle and settle_orchestrator; clients with settle_choices advance via SettleWithoutAnAnswer.
        var withoutSettleChoices = stageId is DesktopDebugPolicy.Settle or DesktopDebugPolicy.SettleOrchestrator
            && reasonCode is "step_failed" or "evidence_missing" or "same_result_after_answer";
        var caps = withoutSettleChoices
            ? flow.Capabilities.Where(c => !string.Equals(c, BrainCellCapabilities.SettleChoices, StringComparison.Ordinal)).ToList()
            : flow.Capabilities;
        var at = stageId switch
        {
            DesktopDebugPolicy.Settle => await ReachTeamSettleAsync(flow, caps),
            DesktopDebugPolicy.SettleOrchestrator => await ReachStuckSettleOrchestratorAsync(flow, caps),
            _ => await ReachDebugAsync(flow, stageId),
        };
        var emptyDocReceipt = new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            TestsPassed = stageId == DesktopDebugPolicy.Verify ? true : null,
            ReviewApproved = stageId == DesktopDebugPolicy.Review ? true : null,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 0 } },
        };
        return reasonCode switch
        {
            "blocked" => ExpectWait(await NextOkAsync(at, stageId, new StepReceipt { Status = ReceiptStatus.Blocked })),
            "action_approval_required" => ExpectWait(await NextOkAsync(at, stageId, new StepReceipt { Status = ReceiptStatus.Blocked, ActionOutcome = ActionOutcome.NeedsApproval })),
            "step_failed" => await FailUntilWaitAsync(at, stageId, new StepReceipt { Status = ReceiptStatus.Failed }),
            "evidence_missing" => await FailUntilWaitAsync(at, stageId, emptyDocReceipt),
            "same_result_after_answer" => await SameResultAfterRetryAsync(at, stageId, new StepReceipt { Status = ReceiptStatus.Failed }),
            _ => throw new InvalidOperationException($"Unsupported desktop-debug question {stageId}/{reasonCode}."),
        };
    }

    // ── Engine question discovery on the paths exercised (extra policy probe for unlisted questions) ──

    private static HashSet<ContractQuestion> DiscoverEngineQuestions(string flowId, IReadOnlyList<string> capabilities, string protocolVersion)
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
        var hasSettleChoices = BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.SettleChoices);
        var issueJson = BrainCellWire.Serialize(new IssueContext { Title = "Question probe" });
        var stages = DiscoverEngineExecuteStages(flowId, capabilities, protocolVersion);
        var filing = SampleFiling();

        switch (flowId)
        {
            case DesktopRequirementsPolicy.WorkflowId:
            {
                var init = DesktopRequirementsPolicy.Initial(protocolVersion: protocolVersion);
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
                var init = DesktopTriagePolicy.Initial(issueJson, protocolVersion);
                foreach (var st in stages)
                {
                    var s = init with { Stage = st };
                    Record(st, DesktopTriagePolicy.Advance(s, WaitForDesktopStepActivity.OutcomeBlocked, null).PendingWait);
                    var atLimit = s with { Attempts = new Dictionary<string, int> { [st] = init.RetryLimit } };
                    Record(st, DesktopTriagePolicy.Advance(atLimit, WaitForDesktopStepActivity.OutcomeBlocked, null).PendingWait);
                    Record(st, DesktopTriagePolicy.Advance(atLimit, WaitForDesktopStepActivity.OutcomeFailed, null).PendingWait);
                    var sameBlocked = s with { AnsweredResultCode = $"{st}|Blocked" };
                    Record(st, DesktopTriagePolicy.Advance(sameBlocked, WaitForDesktopStepActivity.OutcomeBlocked, null).PendingWait);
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
                    issueJson, isChild: false, protocolVersion: protocolVersion,
                    acceptanceSupported: hasAcceptance, fileIssueSupported: hasFileIssue, approvalChanges: hasApprovalChanges);
                var nonCodeIssue = BrainCellWire.Serialize(new IssueContext { Title = "Question probe chore", Labels = new() { "tamma:chore" } });
                var initNonCode = DesktopCyclePolicy.Initial(
                    nonCodeIssue, isChild: false, protocolVersion: protocolVersion,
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

                var fanOutState = init with { Stage = DesktopCyclePolicy.Implement, DelegatesCoding = true };
                var childEscJson = JsonSerializer.Serialize(new[]
                {
                    new DesktopChildResult("child-1", "escalated", "blocked", "implement", "blocked"),
                }, DesktopStepMailbox.Json);
                var childEsc = DesktopCyclePolicy.Advance(fanOutState, WaitForDesktopStepActivity.OutcomeFailed, "{\"status\":\"failed\"}", childEscJson);
                Record(childEsc.Stage, childEsc.PendingWait);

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
                    issueJson, isChild: true, protocolVersion: protocolVersion,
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
                    issueJson, isChild: false, protocolVersion: protocolVersion,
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

                var failGreen = init with
                {
                    Stage = DesktopCodingPolicy.Green,
                    Attempts = new Dictionary<string, int> { [DesktopCodingPolicy.GreenFailures] = init.MaxGreenAttempts - 1 },
                };
                var debugWait = DesktopCodingPolicy.Advance(failGreen, WaitForDesktopStepActivity.OutcomeNeedsRevision, "{\"status\":\"succeeded\",\"tests_passed\":false}");
                Record(debugWait.Stage, debugWait.PendingWait);

                var redRev = init with { Stage = DesktopCodingPolicy.RedReview, ProposedRedTestsSha256 = new string('f', 64) };
                var repeatReceipt = BrainCellWire.Serialize(new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    ReviewApproved = false,
                    Coding = new CodingReceipt { RedChangeRepeat = DesktopCodingPolicy.RedChangeCriterionBacked },
                });
                var redEditWait = DesktopCodingPolicy.Advance(redRev, WaitForDesktopStepActivity.OutcomeNeedsRevision, repeatReceipt);
                Record(redEditWait.Stage, redEditWait.PendingWait);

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
                    protocolVersion: protocolVersion, fileIssueSupported: hasFileIssue, approvalChanges: hasApprovalChanges);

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

                foreach (var extraUsed in new[] { 0, DesktopReviewSettle.ExtraRounds })
                {
                    var team = DesktopReviewSettle.Begin(
                        1, DesktopDebugPolicy.RootCauseReview, DesktopReviewSettle.Team,
                        new List<SettleIssue> { new("r1", "minor", "style") }, 1, extraUsed, new string('a', 64));
                    var atOrc = DesktopDebugPolicy.Advance(
                        init with { Stage = DesktopDebugPolicy.Settle, Settle = team },
                        WaitForDesktopStepActivity.OutcomeSucceeded,
                        "{\"status\":\"succeeded\",\"settle\":{\"votes\":[]}}");
                    var person = DesktopDebugPolicy.Advance(
                        atOrc,
                        WaitForDesktopStepActivity.OutcomeSucceeded,
                        "{\"status\":\"succeeded\"}");
                    Record(person.Stage, person.PendingWait);
                }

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

                if (hasSettleChoices)
                {
                    var withSettleChoices = init with { SettleChoices = true };
                    foreach (var extraUsed in new[] { 0, DesktopReviewSettle.ExtraRounds })
                    {
                        var team = DesktopReviewSettle.Begin(
                            1, DesktopDebugPolicy.RootCauseReview, DesktopReviewSettle.Team,
                            new List<SettleIssue> { new("r1", "minor", "style") }, 1, extraUsed, new string('a', 64));
                        var atOrc = DesktopDebugPolicy.Advance(
                            withSettleChoices with
                            {
                                Stage = DesktopDebugPolicy.Settle,
                                Settle = team,
                                Attempts = new Dictionary<string, int> { [DesktopDebugPolicy.Settle] = withSettleChoices.RetryLimit },
                            },
                            WaitForDesktopStepActivity.OutcomeFailed, null);
                        Record(atOrc.Stage, atOrc.PendingWait);
                        var person = DesktopDebugPolicy.Advance(
                            atOrc with { Attempts = new Dictionary<string, int> { [DesktopDebugPolicy.SettleOrchestrator] = withSettleChoices.RetryLimit } },
                            WaitForDesktopStepActivity.OutcomeFailed, null);
                        Record(person.Stage, person.PendingWait);
                    }

                    foreach (var trigger in new[] { DesktopReviewProgress.StuckReason, DesktopReviewProgress.RoundCapReason })
                    {
                        var settle = DesktopReviewSettle.Begin(
                            1, DesktopDebugPolicy.Review, DesktopReviewSettle.Orchestrator,
                            new List<SettleIssue> { new("f1", "major", "correctness") }, 1, 0, null) with { Trigger = trigger };
                        var settled = DesktopDebugPolicy.Advance(
                            withSettleChoices with
                            {
                                Stage = DesktopDebugPolicy.SettleOrchestrator,
                                Settle = settle,
                                Attempts = new Dictionary<string, int> { [DesktopDebugPolicy.SettleOrchestrator] = withSettleChoices.RetryLimit },
                            },
                            WaitForDesktopStepActivity.OutcomeFailed, null);
                        Record(settled.Stage, settled.PendingWait);
                    }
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

    /// <summary>
    /// Calls <paramref name="build"/> for <paramref name="stage"/>. Only the policy's explicit
    /// <c>"Stage '&lt;name&gt;' has no step."</c> message counts as a non-execute constant; any other
    /// <see cref="InvalidOperationException"/> propagates so a stage that cannot be probed fails loudly.
    /// </summary>
    private static bool AcceptsStep(Func<InternalStep> build, string stage)
    {
        try
        {
            return build().StageId == stage;
        }
        catch (InvalidOperationException ex) when (ex.Message == $"Stage '{stage}' has no step.")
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
            catch (InvalidOperationException ex) when (ex.Message == $"Stage '{stage}' has no step.") { }
            catch (IndexOutOfRangeException) { break; }
        }
        return false;
    }

    // ── Flow navigation through the real bridge ─────────────────────────

    private Task<InternalCellDirectiveResponse> ReachStageAsync(ContractFlow flow, string targetStage, string? protocol = null)
        => flow.Flow switch
        {
            DesktopRequirementsPolicy.WorkflowId => ReachRequirementsAsync(flow, targetStage, protocol),
            DesktopTriagePolicy.WorkflowId => ReachTriageAsync(flow, targetStage, protocol),
            DesktopCyclePolicy.RootWorkflowId => ReachIssueCycleAsync(flow, targetStage, protocol),
            DesktopCyclePolicy.ChildWorkflowId => ReachSubtaskAsync(flow, targetStage, protocol),
            DesktopCodingPolicy.WorkflowId => ReachCodingAsync(flow, targetStage, protocol),
            DesktopDebugPolicy.WorkflowId => ReachDebugAsync(flow, targetStage, protocol),
            _ => throw new InvalidOperationException($"Unknown flow '{flow.Flow}'."),
        };

    private async Task<InternalCellDirectiveResponse> ReachRequirementsAsync(ContractFlow flow, string target, string? protocol = null)
    {
        var r = await StartAsync(flow, protocol: protocol);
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

    private async Task<InternalCellDirectiveResponse> ReachTriageAsync(ContractFlow flow, string target, string? protocol = null)
    {
        var r = await StartAsync(flow, protocol: protocol);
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

    private async Task<InternalCellDirectiveResponse> ReachIssueCycleAsync(ContractFlow flow, string target, string? protocol = null)
    {
        var r = await StartAsync(flow, labels: new List<string> { "tamma:chore" }, protocol: protocol);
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
            r = await DriveCycleToSettleOrchestratorAsync(flow, r, progressing: false);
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

    private async Task<InternalCellDirectiveResponse> ReachSubtaskAsync(ContractFlow flow, string target, string? protocol = null)
    {
        var cycleFlow = FlowOf(DesktopCyclePolicy.RootWorkflowId);
        var parent = await StartAsync(
            cycleFlow,
            labels: new List<string> { "tamma:chore", "fanout" },
            protocol: protocol,
            capabilitiesOverride: flow.Capabilities);
        parent = await NextOkAsync(parent, DesktopCyclePolicy.Plan, new StepReceipt { Status = ReceiptStatus.Succeeded });
        var child = parent.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.First();
        child.WorkflowId.Should().Be(DesktopCyclePolicy.ChildWorkflowId);

        var r = ChildDirective(child, parent);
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

    private async Task<InternalCellDirectiveResponse> ReachCodingAsync(ContractFlow flow, string target, string? protocol = null)
    {
        var r = await StartAsync(flow, protocol: protocol);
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
            r = await DriveCodingToSettleOrchestratorAsync(flow, r, progressing: false);
            r = await NextOkAsync(r, DesktopCodingPolicy.SettleOrchestrator, new StepReceipt { Status = ReceiptStatus.Succeeded });
            var stuckWait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
            return await RespondOkAsync(r, stuckWait.WaitId, DesktopLoopSettle.ChoiceKnownIssue);
        }

        throw new InvalidOperationException($"Unknown desktop-coding stage '{target}'.");
    }

    private async Task<InternalCellDirectiveResponse> ReachDebugAsync(
        ContractFlow flow, string target, string? protocol = null, IReadOnlyList<string>? capabilitiesOverride = null)
    {
        var r = await StartAsync(flow, protocol: protocol, capabilitiesOverride: capabilitiesOverride);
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
            r = await DriveDebugToSettleOrchestratorAsync(flow, r, progressing: false);
            r = await NextOkAsync(r, DesktopDebugPolicy.SettleOrchestrator, new StepReceipt { Status = ReceiptStatus.Succeeded });
            var stuckWait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
            return await RespondOkAsync(r, stuckWait.WaitId, DesktopLoopSettle.ChoiceKnownIssue);
        }

        throw new InvalidOperationException($"Unknown desktop-debug stage '{target}'.");
    }

    // ── Bridge scenario helpers for settle, caps, and retries ───────────

    private string _lastInstanceId = string.Empty;
    private string? _lastBookmarkToken;

    private async Task<InternalAwaitHuman> ExhaustSettleToWaitAsync(InternalCellDirectiveResponse r)
    {
        for (var i = 0; i < 8; i++)
        {
            if (r.Decision is InternalCellDecision.AwaitHuman ah)
            {
                _lastInstanceId = r.ElsaInstanceId;
                _lastBookmarkToken = r.BookmarkToken;
                return ah.Wait;
            }
            var cur = StageOf(r)!;
            r = await NextOkAsync(r, cur, new StepReceipt { Status = ReceiptStatus.Succeeded });
        }
        throw new InvalidOperationException("Settle did not reach an AwaitHuman wait.");
    }

    private async Task<InternalCellDirectiveResponse> ReachTeamSettleAsync(
        ContractFlow flow, IReadOnlyList<string>? capabilitiesOverride = null)
    {
        if (flow.Flow == DesktopCodingPolicy.WorkflowId)
        {
            var r = await ReachCodingAsync(flow, DesktopCodingPolicy.Green);
            return await TriggerCodingRedReviewCapFromGreenAsync(flow, r);
        }
        if (flow.Flow == DesktopDebugPolicy.WorkflowId)
        {
            var r = await ReachDebugAsync(flow, DesktopDebugPolicy.Hypothesize, capabilitiesOverride: capabilitiesOverride);
            for (var round = 1; round <= DesktopDebugPolicy.DefaultMaxRounds; round++)
            {
                r = await NextOkAsync(r, DesktopDebugPolicy.Hypothesize, ReportFor(flow, DesktopDebugPolicy.Hypothesize));
                r = await NextOkAsync(r, DesktopDebugPolicy.Experiment, ReportFor(flow, DesktopDebugPolicy.Experiment));
                r = await NextOkAsync(r, DesktopDebugPolicy.RootCauseStage, ReportFor(flow, DesktopDebugPolicy.RootCauseStage));
                r = await NextOkAsync(r, DesktopDebugPolicy.RootCauseReview, new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    ReviewApproved = false,
                    ReviewIssues = new() { new ReviewIssueRef { Id = "rc1", Severity = "minor", Category = "style" } },
                });
            }
            StageOf(r).Should().Be(DesktopDebugPolicy.Settle);
            return r;
        }
        throw new InvalidOperationException($"Flow '{flow.Flow}' has no team settle stage.");
    }

    private async Task<InternalCellDirectiveResponse> TriggerCodingRedReviewCapFromGreenAsync(ContractFlow flow, InternalCellDirectiveResponse r)
    {
        var editedGreen = flow.Steps.Single(s => s.Stage == DesktopCodingPolicy.Green).Report.DeepClone().AsObject();
        editedGreen["coding"]!.AsObject()["red_tests_sha256"] = new string('f', 64);
        editedGreen["coding"]!.AsObject()["red_change_reason"] = "The test asserted a removed error code.";
        for (var i = 0; i < 6 && StageOf(r) != DesktopCodingPolicy.Settle; i++)
        {
            if (StageOf(r) == DesktopCodingPolicy.Green)
                r = await NextOkAsync(r, DesktopCodingPolicy.Green, ParseReceipt(editedGreen));
            if (StageOf(r) == DesktopCodingPolicy.RedReview)
            {
                r = await NextOkAsync(r, DesktopCodingPolicy.RedReview, new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    ReviewApproved = false,
                    ReviewIssues = new() { new ReviewIssueRef { Id = "t1", Severity = "minor", Category = "style" } },
                });
            }
        }
        StageOf(r).Should().Be(DesktopCodingPolicy.Settle);
        return r;
    }

    private async Task<InternalCellDirectiveResponse> ReachStuckSettleOrchestratorAsync(ContractFlow flow, IReadOnlyList<string> capabilities)
    {
        switch (flow.Flow)
        {
            case DesktopCyclePolicy.RootWorkflowId:
            {
                var r = await StartAsync(flow, labels: new List<string> { "tamma:chore" }, capabilitiesOverride: capabilities);
                r = await NextOkAsync(r, DesktopCyclePolicy.Plan, ReportFor(flow, DesktopCyclePolicy.Plan));
                r = await NextOkAsync(r, DesktopCyclePolicy.Implement, ReportFor(flow, DesktopCyclePolicy.Implement));
                r = await NextOkAsync(r, DesktopCyclePolicy.Verify, ReportFor(flow, DesktopCyclePolicy.Verify));
                r = await NextOkAsync(r, DesktopCyclePolicy.Sync, ReportFor(flow, DesktopCyclePolicy.Sync));
                return await DriveCycleToSettleOrchestratorAsync(flow, r, progressing: false);
            }
            case DesktopCodingPolicy.WorkflowId:
            {
                var r = await StartAsync(flow, capabilitiesOverride: capabilities);
                foreach (var st in new[] { DesktopCodingPolicy.Design, DesktopCodingPolicy.Red, DesktopCodingPolicy.Green, DesktopCodingPolicy.Refactor, DesktopCodingPolicy.Verify })
                    r = await NextOkAsync(r, st, ReportFor(flow, st));
                return await DriveCodingToSettleOrchestratorAsync(flow, r, progressing: false);
            }
            case DesktopDebugPolicy.WorkflowId:
            {
                var r = await StartAsync(flow, capabilitiesOverride: capabilities);
                foreach (var st in new[] { DesktopDebugPolicy.Intake, DesktopDebugPolicy.Gather, DesktopDebugPolicy.Reproduce, DesktopDebugPolicy.Hypothesize, DesktopDebugPolicy.Experiment, DesktopDebugPolicy.RootCauseStage, DesktopDebugPolicy.RootCauseReview, DesktopDebugPolicy.Fix, DesktopDebugPolicy.Verify })
                    r = await NextOkAsync(r, st, ReportFor(flow, st));
                return await DriveDebugToSettleOrchestratorAsync(flow, r, progressing: false);
            }
            default:
                throw new InvalidOperationException($"Flow '{flow.Flow}' has no settle_orchestrator stage.");
        }
    }

    private async Task<InternalCellDirectiveResponse> ReachCycleRoundCapSettleOrchestratorAsync(ContractFlow flow)
    {
        var r = await ReachIssueCycleAsync(flow, DesktopCyclePolicy.Review);
        return await DriveCycleToSettleOrchestratorAsync(flow, r, progressing: true);
    }

    private async Task<InternalCellDirectiveResponse> ReachCodingRoundCapSettleOrchestratorAsync(ContractFlow flow)
    {
        var r = await ReachCodingAsync(flow, DesktopCodingPolicy.SelfReview);
        return await DriveCodingToSettleOrchestratorAsync(flow, r, progressing: true);
    }

    private async Task<InternalCellDirectiveResponse> ReachDebugRoundCapSettleOrchestratorAsync(ContractFlow flow)
    {
        var r = await ReachDebugAsync(flow, DesktopDebugPolicy.Review);
        return await DriveDebugToSettleOrchestratorAsync(flow, r, progressing: true);
    }

    private async Task<InternalCellDirectiveResponse> DriveCycleToSettleOrchestratorAsync(
        ContractFlow flow, InternalCellDirectiveResponse r, bool progressing)
    {
        var reviewRound = 0;
        for (var step = 0; step < 60 && StageOf(r) != DesktopCyclePolicy.SettleOrchestrator; step++)
        {
            var cur = StageOf(r)!;
            if (cur == DesktopCyclePolicy.Review)
            {
                reviewRound++;
                var issueId = progressing ? $"prog-{reviewRound}" : "example-1";
                r = await NextOkAsync(r, cur, new StepReceipt
                {
                    Status = ReceiptStatus.NeedsRevision,
                    ReviewApproved = false,
                    ReviewIssues = new() { new ReviewIssueRef { Id = issueId, Severity = "major", Category = "plan" } },
                });
            }
            else if (cur == DesktopCyclePolicy.Sync)
            {
                r = await NextOkAsync(r, cur, new StepReceipt { Status = ReceiptStatus.Succeeded, Changed = false });
            }
            else
            {
                r = await NextOkAsync(r, cur, ReportFor(flow, cur));
            }
        }
        StageOf(r).Should().Be(DesktopCyclePolicy.SettleOrchestrator);
        return r;
    }

    private async Task<InternalCellDirectiveResponse> DriveCodingToSettleOrchestratorAsync(
        ContractFlow flow, InternalCellDirectiveResponse r, bool progressing)
    {
        for (var round = 0; round < 16 && StageOf(r) != DesktopCodingPolicy.SettleOrchestrator; round++)
        {
            var rej = flow.Steps.Single(s => s.Stage == DesktopCodingPolicy.SelfReview).Report.DeepClone().AsObject();
            rej["review_approved"] = false;
            rej["tests_passed"] = true;
            var issueId = progressing ? $"prog-{round + 1}" : "example-1";
            rej["review_issues"] = new JsonArray(new JsonObject
            {
                ["id"] = issueId,
                ["severity"] = "major",
                ["category"] = "plan",
            });
            rej["coding"]!.AsObject()["tests_total"] = 1;
            rej["coding"]!.AsObject()["change_sha256"] = new string((char)('1' + (round % 9)), 64);
            r = await NextOkAsync(r, DesktopCodingPolicy.SelfReview, ParseReceipt(rej));
            if (StageOf(r) != DesktopCodingPolicy.Green) break;

            var g = flow.Steps.Single(s => s.Stage == DesktopCodingPolicy.Green).Report.DeepClone().AsObject();
            g["coding"]!.AsObject()["tests_total"] = 1;
            g["coding"]!.AsObject()["change_sha256"] = new string("0123456789abcdef"[round % 16], 64);
            r = await NextOkAsync(r, DesktopCodingPolicy.Green, ParseReceipt(g));

            var v = flow.Steps.Single(s => s.Stage == DesktopCodingPolicy.Verify).Report.DeepClone().AsObject();
            v["coding"]!.AsObject()["tests_total"] = 1;
            r = await NextOkAsync(r, DesktopCodingPolicy.Verify, ParseReceipt(v));
        }
        StageOf(r).Should().Be(DesktopCodingPolicy.SettleOrchestrator);
        return r;
    }

    private async Task<InternalCellDirectiveResponse> DriveDebugToSettleOrchestratorAsync(
        ContractFlow flow, InternalCellDirectiveResponse r, bool progressing)
    {
        for (var round = 0; round < 16 && StageOf(r) != DesktopDebugPolicy.SettleOrchestrator; round++)
        {
            var issueId = progressing ? $"prog-{round + 1}" : "example-1";
            r = await NextOkAsync(r, DesktopDebugPolicy.Review, new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                ReviewApproved = false,
                ReviewIssues = new() { new ReviewIssueRef { Id = issueId, Severity = "major", Category = "correctness" } },
            });
            if (StageOf(r) != DesktopDebugPolicy.Fix) break;

            var fixNode = flow.Steps.Single(s => s.Stage == DesktopDebugPolicy.Fix).Report.DeepClone().AsObject();
            fixNode["documents"]!.AsArray()[0]!.AsObject()["sha256"] = new string("0123456789abcdef"[round % 16], 64);
            r = await NextOkAsync(r, DesktopDebugPolicy.Fix, ParseReceipt(fixNode));
            r = await NextOkAsync(r, DesktopDebugPolicy.Verify, ReportFor(flow, DesktopDebugPolicy.Verify));
        }
        StageOf(r).Should().Be(DesktopDebugPolicy.SettleOrchestrator);
        return r;
    }

    private async Task<InternalAwaitHuman> FailUntilWaitAsync(
        InternalCellDirectiveResponse r, string stageId, StepReceipt receipt)
    {
        for (var i = 0; i < 12; i++)
        {
            r = await NextOkAsync(r, stageId, receipt);
            if (r.Decision is InternalCellDecision.AwaitHuman ah)
                return ah.Wait;
        }
        throw new InvalidOperationException($"Stage '{stageId}' did not reach a wait.");
    }

    private async Task<InternalAwaitHuman> SameResultAfterRetryAsync(
        InternalCellDirectiveResponse r, string stageId, StepReceipt receipt)
    {
        for (var i = 0; i < 12; i++)
        {
            r = await NextOkAsync(r, stageId, receipt);
            if (r.Decision is InternalCellDecision.AwaitHuman ah)
            {
                r = await RespondOkAsync(r, ah.Wait.WaitId, "retry", answer: "Try again");
                return ExpectWait(await NextOkAsync(r, stageId, receipt));
            }
        }
        throw new InvalidOperationException($"Stage '{stageId}' did not reach same_result_after_answer.");
    }

    private async Task<InternalAwaitHuman> FailCycleUntilWaitAsync(
        ContractFlow flow, InternalCellDirectiveResponse r, string targetStage, StepReceipt failure)
    {
        for (var i = 0; i < 40; i++)
        {
            if (r.Decision is InternalCellDecision.AwaitHuman ah)
                return ah.Wait;
            var cur = StageOf(r)!;
            if (cur == targetStage)
                r = await NextOkAsync(r, cur, failure);
            else if (targetStage == DesktopCyclePolicy.Repair && cur == DesktopCyclePolicy.Verify)
                r = await NextOkAsync(r, cur, new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = false, LintPassed = true });
            else
                r = await NextOkAsync(r, cur, ReportFor(flow, cur));
        }
        throw new InvalidOperationException($"desktop-issue-cycle '{targetStage}' did not reach a wait.");
    }

    private async Task<InternalAwaitHuman> SameResultCycleAsync(
        ContractFlow flow, InternalCellDirectiveResponse r, string targetStage)
    {
        var failure = new StepReceipt { Status = ReceiptStatus.Failed };
        for (var i = 0; i < 40; i++)
        {
            if (r.Decision is InternalCellDecision.AwaitHuman ah)
            {
                r = await RespondOkAsync(r, ah.Wait.WaitId, "retry", answer: "Try again");
                for (var j = 0; j < 10; j++)
                {
                    if (r.Decision is InternalCellDecision.AwaitHuman same)
                        return same.Wait;
                    var curAfter = StageOf(r)!;
                    r = curAfter == targetStage
                        ? await NextOkAsync(r, curAfter, failure)
                        : targetStage == DesktopCyclePolicy.Repair && curAfter == DesktopCyclePolicy.Verify
                            ? await NextOkAsync(r, curAfter, new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = false, LintPassed = true })
                            : await NextOkAsync(r, curAfter, ReportFor(flow, curAfter));
                }
                break;
            }
            var cur = StageOf(r)!;
            r = cur == targetStage
                ? await NextOkAsync(r, cur, failure)
                : targetStage == DesktopCyclePolicy.Repair && cur == DesktopCyclePolicy.Verify
                    ? await NextOkAsync(r, cur, new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = false, LintPassed = true })
                    : await NextOkAsync(r, cur, ReportFor(flow, cur));
        }
        throw new InvalidOperationException($"desktop-issue-cycle '{targetStage}' did not reach same_result_after_answer.");
    }

    private async Task<InternalAwaitHuman> FailCodingStageUntilWaitAsync(
        ContractFlow flow, InternalCellDirectiveResponse r, string targetStage)
    {
        var missingEvidence = targetStage == DesktopCodingPolicy.Verify
            ? new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true }
            : new StepReceipt { Status = ReceiptStatus.Succeeded };
        for (var i = 0; i < 40; i++)
        {
            if (r.Decision is InternalCellDecision.AwaitHuman ah)
                return ah.Wait;
            var cur = StageOf(r)!;
            r = cur == targetStage
                ? await NextOkAsync(r, cur, missingEvidence)
                : await NextOkAsync(r, cur, ReportFor(flow, cur));
        }
        throw new InvalidOperationException($"desktop-coding '{targetStage}' did not reach retries_exhausted.");
    }

    private async Task<InternalAwaitHuman> SameResultCodingStageAsync(
        ContractFlow flow, InternalCellDirectiveResponse r, string targetStage)
    {
        var missingEvidence = targetStage == DesktopCodingPolicy.Verify
            ? new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true }
            : new StepReceipt { Status = ReceiptStatus.Succeeded };
        for (var i = 0; i < 40; i++)
        {
            if (r.Decision is InternalCellDecision.AwaitHuman ah)
            {
                r = await RespondOkAsync(r, ah.Wait.WaitId, "retry", answer: "Try again");
                for (var j = 0; j < 10; j++)
                {
                    if (r.Decision is InternalCellDecision.AwaitHuman same)
                        return same.Wait;
                    var curAfter = StageOf(r)!;
                    r = curAfter == targetStage
                        ? await NextOkAsync(r, curAfter, missingEvidence)
                        : await NextOkAsync(r, curAfter, ReportFor(flow, curAfter));
                }
                break;
            }
            var cur = StageOf(r)!;
            r = cur == targetStage
                ? await NextOkAsync(r, cur, missingEvidence)
                : await NextOkAsync(r, cur, ReportFor(flow, cur));
        }
        throw new InvalidOperationException($"desktop-coding '{targetStage}' did not reach same_result_after_answer.");
    }

    private async Task RunCodingChildToCompleteAsync(InternalChildSpawn child, InternalCellDirectiveResponse parent)
    {
        var codingFlow = FlowOf(DesktopCodingPolicy.WorkflowId);
        var c = ChildDirective(child, parent);
        foreach (var st in new[]
        {
            DesktopCodingPolicy.Design, DesktopCodingPolicy.Red, DesktopCodingPolicy.Green,
            DesktopCodingPolicy.Refactor, DesktopCodingPolicy.Verify, DesktopCodingPolicy.SelfReview,
        })
        {
            c = await NextOkAsync(c, st, ReportFor(codingFlow, st));
        }
        c.Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    private async Task<InternalCellDirectiveResponse> FanInAsync(
        InternalCellDirectiveResponse parent, InternalChildSpawn child, ChildOutcome outcome, StepReceipt receipt)
    {
        var result = await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "contract",
            Caller = Caller(),
            ElsaInstanceId = parent.ElsaInstanceId,
            BookmarkToken = parent.BookmarkToken,
            StepSeq = 2,
            StageId = DesktopCyclePolicy.Implement,
            Receipt = receipt,
            Children = new() { new InternalChildResult { ElsaInstanceId = child.ElsaInstanceId, Outcome = outcome } },
        }, default));
        result.Ok.Should().BeTrue($"fan-in failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private static InternalCellDirectiveResponse ChildDirective(InternalChildSpawn child, InternalCellDirectiveResponse parent) => new()
    {
        ElsaInstanceId = child.ElsaInstanceId,
        BookmarkToken = child.BookmarkToken,
        WorkflowVersion = parent.WorkflowVersion,
        PackVersion = parent.PackVersion,
        Decision = new InternalCellDecision.Execute(child.Step),
        RunContext = parent.RunContext,
    };

    private static InternalAwaitHuman ExpectWait(InternalCellDirectiveResponse response)
        => response.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

    // ── Bridge & JSON helpers ───────────────────────────────────────────

    private async Task<InternalCellDirectiveResponse> StartAsync(
        ContractFlow flow,
        List<string>? labels = null,
        string? protocol = null,
        IReadOnlyList<string>? capabilitiesOverride = null)
    {
        var proto = protocol ?? flow.Steps[0].Protocol;
        var capabilities = (capabilitiesOverride ?? flow.Capabilities).ToList();
        var seq = Interlocked.Increment(ref _runSeq);
        var request = new InternalCellStartRequest
        {
            RunId = $"contract-{seq}",
            Caller = Caller(),
            WorkflowId = flow.Flow,
            Issue = new IssueContext
            {
                Title = "Contract step test task",
                Summary = "Exercise step contract through the bridge.",
                Labels = labels ?? new List<string>(),
            },
            ProtocolVersion = proto,
            RunContext = new RunContext
            {
                DeviceId = "dev-contract",
                ThreadId = $"thread-{seq}",
                ProjectId = "prj-contract",
                Origin = RunOrigin.Chat,
            },
            Capabilities = capabilities,
        };
        var result = await Bridge(b => b.StartAsync(request, default));
        result.Ok.Should().BeTrue($"start '{flow.Flow}' failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<Elsa.Workflows.State.WorkflowState> StoredStateAsync(string instanceId)
    {
        using var scope = _provider.CreateScope();
        var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
        return await client.ExportStateAsync();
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

    private async Task<List<RunEventDto>> EventsAsync(string instanceId)
    {
        var result = await Bridge(b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "contract",
            Caller = Caller(),
            ElsaInstanceId = instanceId,
        }, default));
        result.Ok.Should().BeTrue($"events for '{instanceId}' failed: {result.StatusCode} {result.Error}");
        return result.Value!.Events;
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
