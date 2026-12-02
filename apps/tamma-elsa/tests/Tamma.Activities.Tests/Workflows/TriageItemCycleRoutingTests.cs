using System.Reflection;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Runtime.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.Documents;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 39-15 (D5/D8) — routing pins for the MIGRATED <see cref="TriageItemCycleWorkflow"/>.
/// The 4-role panel is now the lifecycle REVIEW stage inside the <c>triage-po-decision</c>
/// binding — the <c>triage-panel-review</c> dispatch + PanelUsable gate are DELETED. The
/// cycle gates on the context stage's fail-closed signal and the TYPED decision, threads
/// <c>findingsDocumentId</c> into the PO dispatch, and declares
/// <c>[ResumeBehavior(LatestStateReEntry)]</c> with an apply-idempotence gate on the item's
/// accepted triage-decision. All terminals reach Finish (no deadlock).
/// </summary>
[TestFixture]
public class TriageItemCycleRoutingTests
{
    private Flowchart _flowchart = null!;

    [SetUp]
    public void SetUp()
    {
        var builder = WorkflowTestHelper.BuildWorkflow(new TriageItemCycleWorkflow());
        _flowchart = WorkflowTestHelper.GetFlowchart(builder);
    }

    [Test]
    public void Workflow_BuildsWithExpectedDefinitionId()
    {
        var builder = WorkflowTestHelper.BuildWorkflow(new TriageItemCycleWorkflow());
        builder.Object.DefinitionId.Should().Be("triage-item-cycle");
    }

    [Test]
    public void Workflow_HasNoPanelDispatch_PanelIsTheLifecycleReviewStageNow()
    {
        _flowchart.Activities.OfType<DispatchWorkflow>()
            .Where(d => ReadDefinitionId(d) == "triage-panel-review").Should().BeEmpty(
                "the 4-role panel is the triage-decision lifecycle REVIEW stage now (D5)");
        _flowchart.Activities.OfType<FlowDecision>().Select(d => d.Id)
            .Should().NotContain("PanelUsable", "the panel-usable gate is gone with the panel dispatch");
    }

    // ── Re-entry + apply-idempotence (D8) ──

    [Test]
    public void Workflow_DeclaresLatestStateReEntry_WithComputeNode()
    {
        var decl = typeof(TriageItemCycleWorkflow).GetCustomAttribute<ResumeBehaviorAttribute>(inherit: false);
        decl.Should().NotBeNull();
        decl!.Mode.Should().Be(ResumeMode.LatestStateReEntry);
        _flowchart.Activities.OfType<ComputeReEntryPositionActivity>().Should().ContainSingle();
    }

    [Test]
    public void AlreadyCompleteReEntry_ShortCircuitsToOneIdempotentCompleted_NoReApply()
    {
        HasEdge("SkipIssue", "True", "OutReentryResult").Should().BeTrue();
        Reachable("OutReentryResult").Should().NotContain("SplitIssue");
        HasEdge("ReadPositionStage", null, "AlreadyComplete").Should().BeTrue();
        HasEdge("AlreadyComplete", "True", "EmitCycleCompletedReentry").Should().BeTrue();
        HasEdge("EmitCycleCompletedReentry", null, "OutReentryResult").Should().BeTrue();
        HasEdge("OutReentryResult", null, "Finish").Should().BeTrue();

        // The re-entry short-circuit must NOT re-dispatch context/po or re-apply.
        var reach = Reachable("EmitCycleCompletedReentry");
        reach.Should().NotContain("GatherTriageContext");
        reach.Should().NotContain("PODecision");
        reach.Should().NotContain("ApplyLabels");
        reach.Should().NotContain("MarkTriaging");

        // Fresh / mid-flow re-entry → the normal cycle.
        HasEdge("AlreadyComplete", "False", "EmitCycleStarted").Should().BeTrue();
    }

    // ── Steps: mark → context → ambiguity → criteria → decision → split → labels → unmark ──

    [Test]
    public void Issue_is_marked_triaging_before_context_and_unmarked_before_the_terminal()
    {
        HasEdge("EmitCycleStarted", null, "IsIssueAtStart").Should().BeTrue();
        HasEdge("IsIssueAtStart", "True", "MarkTriaging").Should().BeTrue();
        HasEdge("MarkTriaging", null, "MarkerAdded").Should().BeTrue();
        HasEdge("MarkerAdded", "True", "GatherTriageContext").Should().BeTrue();
        HasEdge("MarkerAdded", "False", "SetMarkFailedReason").Should().BeTrue();
        HasEdge("IsIssueAtStart", "False", "GatherTriageContext").Should().BeTrue("alerts have no issue to label");
        HasEdge("IsIssueAtEnd", "True", "UnmarkTriaging").Should().BeTrue();
        HasEdge("UnmarkTriaging", null, "MarkerRemoved").Should().BeTrue();
        HasEdge("MarkerRemoved", "True", "EmitCycleTerminal").Should().BeTrue();
        HasEdge("MarkerRemoved", "False", "SetUnmarkFailedReason").Should().BeTrue();
    }

    [Test]
    public void Dispatches_target_the_triage_flows()
    {
        Dispatch("GatherTriageContext").Should().Be("triage-context-gathering");
        Dispatch("Clarify").Should().Be("triage-ambiguity");
        Dispatch("WriteAcceptanceCriteria").Should().Be("acceptance-criteria-authoring");
        Dispatch("PODecision").Should().Be("triage-po-decision");
        Dispatch("SplitIssue").Should().Be("triage-split");
    }

    [Test]
    public void Happy_path_runs_every_step_in_order()
    {
        HasEdge("ExtractContext", null, "ContextGathered").Should().BeTrue();
        HasEdge("ContextGathered", "True", "Clarify").Should().BeTrue();
        HasEdge("ExtractAmbiguity", null, "AmbiguityOk").Should().BeTrue();
        HasEdge("AmbiguityOk", "True", "NeedsCriteria").Should().BeTrue();
        HasEdge("NeedsCriteria", "True", "WriteAcceptanceCriteria").Should().BeTrue();
        HasEdge("NeedsCriteria", "False", "PODecision").Should().BeTrue();
        HasEdge("CriteriaOk", "True", "PODecision").Should().BeTrue();
        HasEdge("DecisionOK", "True", "SplitWanted").Should().BeTrue();
        HasEdge("SplitWanted", "True", "SplitIssue").Should().BeTrue();
        HasEdge("SplitWanted", "False", "BuildApplyInputs").Should().BeTrue();
        HasEdge("ExtractSplit", null, "BuildApplyInputs").Should().BeTrue();
        HasEdge("BuildApplyInputs", null, "SeedFailedResult").Should().BeTrue();
        HasEdge("SeedFailedResult", null, "ApplyLabels").Should().BeTrue();
    }

    [Test]
    public void Every_failure_still_writes_labels_and_removes_the_marker()
    {
        foreach (var (gate, setter) in new[]
                 {
                     ("ContextGathered", "SetContextFailedReason"),
                     ("AmbiguityOk", "SetAmbiguityFailedReason"),
                     ("CriteriaOk", "SetCriteriaFailedReason"),
                     ("DecisionOK", "SetDecisionFailedReason"),
                 })
        {
            HasEdge(gate, "False", setter).Should().BeTrue();
            HasEdge(setter, null, "SeedFailedResult").Should().BeTrue();
            Reachable(setter).Should().Contain(new[] { "ApplyLabels", "UnmarkTriaging" });
            Reachable(setter).Should().NotContain(new[] { "PODecision", "SplitIssue" });
        }
    }

    [Test]
    public void AllGates_HaveNoUnconditionalFallthrough()
    {
        foreach (var gateId in new[] { "AlreadyComplete", "IsIssueAtStart", "ContextGathered", "AmbiguityOk", "NeedsCriteria", "CriteriaOk", "DecisionOK", "SplitWanted", "IsIssueAtEnd" })
        {
            var fromGate = _flowchart.Connections.Where(c => c.Source.Activity.Id == gateId).ToList();
            fromGate.Should().NotBeEmpty();
            fromGate.Should().OnlyContain(c => c.Source.Port == "True" || c.Source.Port == "False",
                $"gate '{gateId}' must branch only on True/False");
        }
    }

    [Test]
    public void Apply_failure_still_unmarks_and_ends_failed()
    {
        HasEdge("ApplyLabels", "Success", "IsIssueAtEnd").Should().BeTrue();
        HasEdge("ApplyLabels", "Failure", "SetApplyFailedReason").Should().BeTrue();
        HasEdge("SetApplyFailedReason", null, "IsIssueAtEnd").Should().BeTrue();
        HasEdge("EmitCycleTerminal", null, "OutResult").Should().BeTrue();
        HasEdge("OutResult", null, "Finish").Should().BeTrue();
    }

    [Test]
    public void Workflow_SeedsFailClosedItemResultBeforeApply()
    {
        var seed = _flowchart.Activities.OfType<SetOutput>().FirstOrDefault(o => o.Id == "SeedFailedResult");
        seed.Should().NotBeNull();
        ReadOutputName(seed!).Should().Be("itemResult");
    }

    [Test]
    public void Workflow_UsesContinueWithIncidentsStrategy()
    {
        var builder = WorkflowTestHelper.BuildWorkflow(new TriageItemCycleWorkflow());
        builder.Object.WorkflowOptions.IncidentStrategyType
            .Should().Be(typeof(Elsa.Workflows.IncidentStrategies.ContinueWithIncidentsStrategy));
    }

    [Test]
    public void EveryTerminal_EmitsAnItemResultOutput()
    {
        var itemResultNodes = _flowchart.Activities.OfType<SetOutput>()
            .Where(o => ReadOutputName(o) == "itemResult").Select(o => o.Id).ToList();
        itemResultNodes.Should().Contain(new[] { "OutResult", "OutReentryResult" });
    }

    private string? Dispatch(string id)
    {
        var d = _flowchart.Activities.OfType<DispatchWorkflow>().FirstOrDefault(x => x.Id == id);
        d.Should().NotBeNull($"dispatch '{id}' exists");
        return ReadDefinitionId(d!);
    }

    [Test]
    public void EveryActivity_RoutesToATerminal_NoDanglingEdge()
    {
        var allIds = _flowchart.Activities.Select(a => a.Id!).ToHashSet();
        var sources = _flowchart.Connections.Select(c => c.Source.Activity.Id!).ToHashSet();
        foreach (var id in allIds.Where(i => i != "Finish"))
            sources.Should().Contain(id, $"activity '{id}' must route somewhere");
    }

    private EmitTriageCycleEventActivity? CycleEventNode(string id)
        => _flowchart.Activities.OfType<EmitTriageCycleEventActivity>().FirstOrDefault(a => a.Id == id);

    private static string? ReadOutputName(SetOutput output)
    {
        var value = output.OutputName;
        var expression = value?.GetType().GetProperty("Expression")?.GetValue(value)
            as Elsa.Expressions.Models.Expression;
        return expression?.Value?.ToString();
    }

    // An edge into a WaitAny join (FlowJoins.WaitAny → "<target>Join") counts as an edge to the target.
    private bool HasEdge(string sourceId, string? port, string targetId)
        => _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == sourceId &&
            (port == null || c.Source.Port == port) &&
            (c.Target.Activity.Id == targetId || c.Target.Activity.Id == targetId + "Join"));

    private HashSet<string> Reachable(string startId)
    {
        var seen = new HashSet<string>();
        var queue = new Queue<string>();
        queue.Enqueue(startId);
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            foreach (var c in _flowchart.Connections.Where(c => c.Source.Activity.Id == id))
            {
                var t = c.Target.Activity.Id;
                if (t != null && seen.Add(t)) queue.Enqueue(t);
            }
        }
        return seen;
    }

    private static string? ReadDefinitionId(DispatchWorkflow dispatch)
    {
        var prop = typeof(DispatchWorkflow).GetProperty("WorkflowDefinitionId");
        var value = prop?.GetValue(dispatch);
        var expression = value?.GetType().GetProperty("Expression")?.GetValue(value)
            as Elsa.Expressions.Models.Expression;
        return expression?.Value?.ToString();
    }
}
