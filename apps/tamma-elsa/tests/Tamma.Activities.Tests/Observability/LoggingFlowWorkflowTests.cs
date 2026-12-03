using System.Reflection;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.ADL;
using Tamma.Activities.Observability;
using Tamma.Activities.Policy;
using Tamma.Activities.Tests.Workflows;
using Tamma.Activities.Tests.Workflows.DeadEnds;
using Tamma.Core.Documents.Resume;
using Tamma.Core.Observability;
using Tamma.ElsaServer.Workflows;
using ElsaFlowGraph = Elsa.Workflows.Activities.Flowchart.Models.FlowGraph;

namespace Tamma.Activities.Tests.Observability;

/// <summary>Structure of the two logging flows: add-logging and prod-logging-setup.</summary>
[TestFixture]
public class LoggingFlowWorkflowTests
{
    private static FlowGraph AddLoggingGraph() => new(new AddLoggingWorkflow());
    private static FlowGraph SetupGraph() => new(new ProdLoggingSetupWorkflow());

    private static IEnumerable<WorkflowBase> Flows()
    {
        yield return new AddLoggingWorkflow();
        yield return new ProdLoggingSetupWorkflow();
    }

    [Test]
    public void DefinitionIds()
    {
        AddLoggingWorkflow.DefinitionId.Should().Be("add-logging");
        ProdLoggingSetupWorkflow.DefinitionId.Should().Be("prod-logging-setup");
        ProdLoggingSetupWorkflow.SetupActionKey.Should().Be("effect:observability.setup");
    }

    [TestCaseSource(nameof(Flows))]
    public void SuspendsOnlyOnAgentRuns(WorkflowBase flow)
    {
        var attr = flow.GetType().GetCustomAttribute<ResumeBehaviorAttribute>();
        attr.Should().NotBeNull();
        attr!.SuspendActivities.Should().Equal(typeof(WaitForAgentRunActivity));
    }

    [TestCaseSource(nameof(Flows))]
    public void NoImplicitJoins_EveryConvergenceIsAWaitAny(WorkflowBase flow)
    {
        var chart = new FlowGraph(flow).Flowchart;
        var graph = new ElsaFlowGraph(chart.Connections, chart.Start);
        foreach (var a in chart.Activities.Where(a => a is not FlowJoin))
            graph.GetForwardInboundConnections(a).Count.Should().BeLessThan(2, $"'{a.Id}' would be an implicit join");
    }

    [TestCaseSource(nameof(Flows))]
    public void EveryAgentRunOutcomeIsRouted(WorkflowBase flow)
    {
        var g = new FlowGraph(flow);
        foreach (var run in g.Flowchart.Activities.OfType<WaitForAgentRunActivity>())
            g.Ports(run.Id).Should().BeEquivalentTo(LoggingFlowPartsPorts, $"'{run.Id}' must route every outcome");
        foreach (var p in g.Flowchart.Activities.OfType<ResolveReviewPromptActivity>())
            g.Ports(p.Id).Should().BeEquivalentTo(new[] { "Resolved", "Failed" });
    }

    private static readonly string[] LoggingFlowPartsPorts = { "Received", "Timeout", "Failed" };

    [TestCaseSource(nameof(Flows))]
    public void StepsNameRolesAndActions_NeverAProviderOrABackend(WorkflowBase flow)
    {
        var file = flow is AddLoggingWorkflow ? "AddLoggingWorkflow.cs" : "ProdLoggingSetupWorkflow.cs";
        var source = File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory,
            "..", "..", "..", "..", "..", "src", "Tamma.ElsaServer", "Workflows", file));
        source.Should().NotContain("AgentProvider");
        foreach (var product in new[] { "Grafana", "Loki", "Datadog", "Elastic", "CloudWatch", "Sentry", "Tempo", "Prometheus" })
            source.Should().NotContain(product);
    }

    [TestCaseSource(nameof(Flows))]
    public void DataCheckEvents_CarryVerdictAndCount_NeverTheReviewersWords(WorkflowBase flow)
    {
        // A data check that finds a leak may quote the leaked value; the audit trail must not copy it.
        var file = flow is AddLoggingWorkflow ? "AddLoggingWorkflow.cs" : "ProdLoggingSetupWorkflow.cs";
        var source = File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory,
            "..", "..", "..", "..", "..", "src", "Tamma.ElsaServer", "Workflows", file));
        var start = source.IndexOf("LoggingFlow.DataCheckEventType(", StringComparison.Ordinal);
        start.Should().BeGreaterThan(0);
        var block = source[start..source.IndexOf("});", start, StringComparison.Ordinal)];
        block.Should().NotContain("detail").And.NotContain("notes").And.NotContain("summary", "only the verdict and the count are recorded");
        source.Should().NotContain("writes: {notes.Get(ctx)}", "a rejected run's reason does not quote the findings");
    }

    // ── add-logging ──

    [Test]
    public void AddLogging_WriteIsDeveloperAddObservability()
    {
        var run = AddLoggingGraph().Activity<WaitForAgentRunActivity>("WriteLogging");
        run.Role.Expression!.Value.Should().Be("developer");
        run.Action.Expression!.Value.Should().Be("add-observability");
        run.Task.Expression!.Value.Should().Be("implement");
    }

    [Test]
    public void AddLogging_DataCheckIsSecurityAuditSecrets_ThenCodeReview()
    {
        var g = AddLoggingGraph();
        var data = g.Activity<ResolveReviewPromptActivity>("ResolveDataCheckPrompt");
        data.Role.Expression!.Value.Should().Be("security");
        data.Action.Expression!.Value.Should().Be("audit-secrets");
        var code = g.Activity<ResolveReviewPromptActivity>("ResolveLoggingReviewPrompt");
        code.Role.Expression!.Value.Should().Be("senior_developer");
        code.Action.Expression!.Value.Should().Be("code-review");
        g.Activity<WaitForAgentRunActivity>("DataCheck").Task.Expression!.Value.Should().Be("review");
    }

    [Test]
    public void AddLogging_OneLoopHeader_WriteThenDataCheckThenReviewThenShip()
    {
        var g = AddLoggingGraph();
        g.HasEdge("AddLoggingBranchOk", "AddLoggingNextStep", "True").Should().BeTrue();
        g.HasEdge("AddLoggingNextStep", "WriteLogging", LoggingFlow.Step.Write).Should().BeTrue();
        g.HasEdge("AddLoggingNextStep", "ResolveDataCheckPrompt", LoggingFlow.Step.DataCheck).Should().BeTrue();
        g.HasEdge("AddLoggingNextStep", "ResolveLoggingReviewPrompt", LoggingFlow.Step.CodeReview).Should().BeTrue();
        g.HasEdge("AddLoggingNextStep", "AddLoggingPullRequest", LoggingFlow.Step.Ship).Should().BeTrue();
        g.HasEdge("AddLoggingNextStep", "SetLoggingRejected", LoggingFlow.Step.NeedsHuman).Should().BeTrue();
        g.HasEdge("AddLoggingNextStep", "SetLoggingReviewFailed", LoggingFlow.Step.Failed).Should().BeTrue();
        g.HasEdge("EmitLogSignalWritten", "AddLoggingNextStep").Should().BeTrue();
        g.HasEdge("EmitDataCheck", "AddLoggingNextStep").Should().BeTrue();
        g.HasEdge("EmitLogSignalReviewed", "AddLoggingNextStep").Should().BeTrue();
    }

    [Test]
    public void AddLogging_ShipsThroughAPersonsMerge_ThenTheDeployPipeline()
    {
        var g = AddLoggingGraph();
        g.HasEdge("AddLoggingCiOk", "AddLoggingWaitMerged", "True").Should().BeTrue();
        g.HasEdge("AddLoggingWaitMerged", "AddLoggingDeploy", "Merged").Should().BeTrue();
        g.HasEdge("AddLoggingDeployOk", "SetLoggingAdded", "True").Should().BeTrue();
        g.HasEdge("SetLoggingAdded", "EmitLogSignalAdded").Should().BeTrue();
        // Nothing merges without a person: the flow never dispatches merge-approval or a merge.
        g.Flowchart.Activities.OfType<Elsa.Workflows.Runtime.Activities.DispatchWorkflow>()
            .Select(d => d.WorkflowDefinitionId.Expression!.Value).Should().NotContain(new object[] { "merge", "merge-approval" });
    }

    [Test]
    public void AddLogging_EveryOtherEnd_TellsAPersonOnTheIssue()
    {
        var g = AddLoggingGraph();
        foreach (var end in new[] { "SetLoggingGapInvalid", "SetLoggingIssueFailed", "SetLoggingBranchFailed", "SetLoggingWriteFailed",
                     "SetLoggingRejected", "SetLoggingReviewFailed", "SetLoggingPrFailed", "SetLoggingCiFailed",
                     "SetLoggingMergeTimeout", "SetLoggingDeployFailed" })
        {
            g.HasEdge(end, "AddLoggingHasIssue").Should().BeTrue(end);
            g.Reachable(end).Should().NotContain("EmitLogSignalAdded", end);
        }
        g.HasEdge("AddLoggingHasIssue", "AddLoggingNotifyIssue", "True").Should().BeTrue();
        g.Reachable("AddLoggingHasIssue", "True").Should().Contain(new[] { "EmitLogSignalEnded", "SetAddLoggingOutputs", "FinishAddLogging" });
    }

    [Test]
    public void AddLogging_AnUnreadableGap_StopsBeforeAnyRun()
    {
        var g = AddLoggingGraph();
        g.HasEdge("AddLoggingGapOk", "SetLoggingGapInvalid", "False").Should().BeTrue();
        g.Reachable("AddLoggingGapOk", "False").Should().NotContain("WriteLogging");
    }

    // ── prod-logging-setup ──

    [Test]
    public void Setup_ModeSplitsIntoCheckAndSetup()
    {
        var g = SetupGraph();
        g.HasEdge("ProdLoggingIsCheck", "ResolveObsCheckPrompt", "True").Should().BeTrue();
        g.HasEdge("ProdLoggingIsCheck", "EmitObsSetupStarted", "False").Should().BeTrue();
        g.Reachable("ProdLoggingIsCheck", "True").Should().NotContain("PlanObservability");
    }

    [Test]
    public void Check_IsDevopsMonitorHealthOnTheBase_AndAFailureFilesAnIssue()
    {
        var g = SetupGraph();
        var prompt = g.Activity<ResolveReviewPromptActivity>("ResolveObsCheckPrompt");
        prompt.Role.Expression!.Value.Should().Be("devops");
        prompt.Action.Expression!.Value.Should().Be("monitor-health");
        g.HasEdge("ObsCheckPassed", "SetObsCheckPassed", "True").Should().BeTrue();
        g.HasEdge("ObsCheckPassed", "SetObsCheckFailed", "False").Should().BeTrue();
        g.HasEdge("SetObsCheckFailed", "FileObsCheckIssue").Should().BeTrue();
        g.HasEdge("FileObsCheckIssue", "EmitObsCheckFailed").Should().BeTrue();
        // No verdict is a failed check (fail closed).
        g.HasEdge("ObsCheckNoVerdict", "ObsCheckPassed").Should().BeTrue();
        g.Reachable("ObsCheckPassed", "True").Should().NotContain("FileObsCheckIssue");
    }

    [Test]
    public void Setup_PlanThenImplementThenDataCheck_WithRolesAndActions()
    {
        var g = SetupGraph();
        var plan = g.Activity<WaitForAgentRunActivity>("PlanObservability");
        plan.Role.Expression!.Value.Should().Be("devops");
        plan.Action.Expression!.Value.Should().Be("plan-observability");
        var impl = g.Activity<WaitForAgentRunActivity>("ImplementObservability");
        impl.Role.Expression!.Value.Should().Be("devops");
        impl.Action.Expression!.Value.Should().Be("implement-infrastructure");
        var data = g.Activity<ResolveReviewPromptActivity>("ResolveObsDataCheckPrompt");
        data.Role.Expression!.Value.Should().Be("security");
        data.Action.Expression!.Value.Should().Be("audit-secrets");
        g.HasEdge("ObsPlanValid", "SetObsPlanFailed", "False").Should().BeTrue();
        g.HasEdge("EmitObsSetupPlanned", "ObsNextStep").Should().BeTrue();
        g.HasEdge("ObsNextStep", "ImplementObservability", LoggingFlow.Step.Write).Should().BeTrue();
        g.HasEdge("ObsNextStep", "ResolveObsDataCheckPrompt", LoggingFlow.Step.DataCheck).Should().BeTrue();
        g.HasEdge("ObsNextStep", "ObsPullRequest", LoggingFlow.Step.Ship).Should().BeTrue();
    }

    [Test]
    public void Setup_ProdChangeGoesThroughTheGovernanceGate_AfterAPersonMerges()
    {
        var g = SetupGraph();
        var gate = g.Activity<CheckActionGateActivity>("CheckObsSetupGate");
        gate.ActionKey.Expression!.Value.Should().Be("effect:observability.setup");
        g.HasEdge("ObsPrOk", "ObsPostPlan", "True").Should().BeTrue();
        // Merging counts as approval only once the plan and its cost are on the pull request.
        g.HasEdge("ObsPostPlan", "ObsCi", "Posted").Should().BeTrue();
        g.HasEdge("ObsPostPlan", "SetObsPlanNotPosted", "Failed").Should().BeTrue();
        g.Reachable("ObsPostPlan", "Failed").Should().NotContain("ObsDeploy");
        g.HasEdge("ObsWaitMerged", "CheckObsSetupGate", "Merged").Should().BeTrue();
        // Every gate outcome is wired; only Automated (and a real grant) deploys.
        g.Ports("CheckObsSetupGate").Should().BeEquivalentTo(CheckActionGateActivity.Edges);
        g.HasEdge("CheckObsSetupGate", "SetObsBlocked", CheckActionGateActivity.EdgeRequiresHuman).Should().BeTrue();
        g.HasEdge("CheckObsSetupGate", "SetObsBlocked", CheckActionGateActivity.EdgeDenied).Should().BeTrue();
        g.HasEdge("ObsGateAutomates", "ObsDeploy", "True").Should().BeTrue();
        g.HasEdge("ObsGateAutomates", "SetObsBlocked", "False").Should().BeTrue();
        g.Reachable("CheckObsSetupGate", CheckActionGateActivity.EdgeRequiresHuman).Should().NotContain("ObsDeploy");
        g.Reachable("CheckObsSetupGate", CheckActionGateActivity.EdgeDenied).Should().NotContain("ObsDeploy");
        g.Reachable("ObsWaitMerged", "TimedOut").Should().NotContain("ObsDeploy");
        g.HasEdge("ObsDeployOk", "SetObsSetUp", "True").Should().BeTrue();
        g.HasEdge("SetObsSetUp", "EmitObsSetupCompleted").Should().BeTrue();
    }

    [Test]
    public void Setup_DeploysOnlyOnAnExplicitAutomatedAnswer_EvenObserveOnly()
    {
        ProdLogging.GateAutomates(GovernanceEvaluateResponse.OutcomeAutomated).Should().BeTrue();
        ProdLogging.GateAutomates(GovernanceEvaluateResponse.OutcomeDenied).Should().BeFalse();
        ProdLogging.GateAutomates(GovernanceEvaluateResponse.OutcomeRequiresHuman).Should().BeFalse();
        ProdLogging.GateAutomates(CheckActionGateActivity.OutcomeUnavailable).Should().BeFalse();
        ProdLogging.GateAutomates("").Should().BeFalse();
        ProdLogging.GateAutomates(null).Should().BeFalse();
    }

    [Test]
    public void Setup_EveryOtherEnd_TellsAPersonOnTheIssue()
    {
        var g = SetupGraph();
        foreach (var end in new[] { "SetObsRepoMissing", "SetObsIssueFailed", "SetObsBranchFailed", "SetObsPlanFailed",
                     "SetObsImplementFailed", "SetObsRejected", "SetObsReviewFailed", "SetObsPrFailed", "SetObsCiFailed",
                     "SetObsMergeTimeout", "SetObsBlocked", "SetObsDeployFailed", "SetObsPlanNotPosted" })
        {
            g.HasEdge(end, "ObsHasIssue").Should().BeTrue(end);
            g.Reachable(end).Should().NotContain("EmitObsSetupCompleted", end);
        }
    }

    [Test]
    public void Event_CarriesTheDcbTags()
    {
        var tenant = Guid.NewGuid();
        var evt = EmitObservabilityEventActivity.BuildTammaEvent(ObservabilityEvents.RedactionLeak, "add-logging", 42, 7,
            "acme/web", tenant, Tamma.Activities.Docs.EmitDocsEventActivity.ParseData("""{"verdict":"changes"}"""));
        evt.EventType.Should().Be("LOG.REDACTION.LEAK");
        evt.Status.Should().Be("error");
        evt.Tags["flow"].Should().Be("add-logging");
        evt.Tags["issueNumber"].Should().Be("42");
        evt.Tags["prNumber"].Should().Be("7");
        evt.Tags["repository"].Should().Be("acme/web");
        evt.Tags["tenantId"].Should().Be(tenant.ToString("D"));
        evt.Data.Should().ContainKey("verdict");

        var check = EmitObservabilityEventActivity.BuildTammaEvent(ObservabilityEvents.CheckPassed, "prod-logging-setup", 0, 0, "acme/web", null, null);
        check.Status.Should().Be("success");
        check.Tags.Should().NotContainKey("issueNumber");
    }
}
