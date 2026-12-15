using System.Reflection;
using System.Text.Json;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Runtime.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.Documents;
using Tamma.Activities.Incidents;
using Tamma.Activities.Tests.Workflows.DeadEnds;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 41-22 — <c>incident-response</c> is a sequencer, not a producer (plan D2): it
/// dispatches the three stage bindings and, only when the accepted plan asks for a rollback,
/// <c>emergency-rollback</c>. It never calls the <c>(devops, rollback)</c> cell and never starts
/// <c>deployment-pipeline</c> (AC3's negative half).
/// </summary>
[TestFixture]
public class IncidentResponseWorkflowStructureTests
{
    private static FlowGraph Graph() => new(new IncidentResponseWorkflow());

    private static List<Elsa.Workflows.IActivity> All()
        => StructureWalk.All(WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(new IncidentResponseWorkflow())));

    [Test]
    public void DispatchesExactlyTheThreeStages_AndEmergencyRollback()
    {
        All().OfType<DispatchWorkflow>().Select(StructureWalk.LiteralDefId).Should().BeEquivalentTo(new[]
        {
            "incident-diagnosis", "incident-response-plan", "emergency-rollback", "incident-postmortem",
        });
    }

    [Test]
    public void NeverCallsTheRollbackCell_NorStartsTheDeploymentPipeline()
    {
        var ids = All().OfType<DispatchWorkflow>().Select(StructureWalk.LiteralDefId).ToList();
        ids.Should().NotContain(new[] { "llm-call", "deployment-pipeline", "document-lifecycle" });

        var rollback = TaxonomyDriftBuildTests.MaterializeDispatchInput(nameof(IncidentResponseWorkflow), "DispatchEmergencyRollback");
        rollback.Should().NotBeNull();
        rollback!.Keys.Should().NotContain(new[] { "requireApproval", "role", "action", "producerRole", "producerAction" },
            "the rollback is emergency-rollback's, which always waits for a person; nothing here can skip that");
        rollback.Keys.Should().Contain(new[] { "repository", "tenantId", "reason", "correlationId" });
    }

    [Test]
    public void TheRollback_IsOnlyReachedFromAnAcceptedPlanThatAsksForIt_AndNotAlreadyDone()
    {
        var g = Graph();
        g.HasEdge("PlanAccepted", "ReadRollbackStep", "True").Should().BeTrue();
        g.HasEdge("PlanAsksRollback", "FindEarlierRollback", "True").Should().BeTrue();
        g.HasEdge("PlanAsksRollback", "SetNoRollback", "False").Should().BeTrue();
        g.HasEdge("FindEarlierRollback", "AlreadyRolledBack", FindIncidentRollbackActivity.OutcomeDone).Should().BeTrue();
        g.HasEdge("AlreadyRolledBack", "SetAlreadyRolledBack", "True").Should().BeTrue();
        g.HasEdge("AlreadyRolledBack", "EmitRollbackRequested", "False").Should().BeTrue();
        g.HasEdge("EmitRollbackRequested", "DispatchEmergencyRollback").Should().BeTrue();

        g.Reachable("PlanAsksRollback", "False").Should().NotContain("DispatchEmergencyRollback");
        g.Reachable("AlreadyRolledBack", "True").Should().NotContain("DispatchEmergencyRollback");
        g.Reachable("PlanAccepted", "False").Should().NotContain("DispatchEmergencyRollback");
        g.Reachable("DiagnosisAccepted", "False").Should().NotContain(new[] { "DispatchResponsePlan", "DispatchEmergencyRollback", "DispatchPostmortem" });
    }

    [Test]
    public void EveryRollbackPath_StillWritesThePostmortem()
    {
        var g = Graph();
        foreach (var (node, port) in new[] { ("PlanAsksRollback", "False"), ("AlreadyRolledBack", "True"), ("AlreadyRolledBack", "False") })
            g.Reachable(node, port).Should().Contain("DispatchPostmortem", $"{node}/{port}");
    }

    [Test]
    public void EveryExit_IsTheOneOutputRegion_WithALoudFailure()
    {
        All().OfType<Finish>().Should().BeEmpty();
        var g = Graph();
        g.Reachable("DiagnosisAccepted", "False").Should().Contain(new[] { "EmitResponseFailed", "ExposeOutput" });
        g.Reachable("PlanAccepted", "False").Should().Contain(new[] { "EmitResponseFailed", "ExposeOutput" });
        g.Reachable("PostmortemAccepted", "False").Should().Contain(new[] { "EmitResponseFailed", "ExposeOutput" });
        g.Reachable("PostmortemAccepted", "True").Should().Contain(new[] { "EmitResponseResolved", "ExposeOutput" });
        EmitDomainLifecycleEventActivity.StatusForEvent(IncidentEvents.ResponseFailed).Should().Be("error");
        EmitDomainLifecycleEventActivity.StatusForEvent(IncidentEvents.ResponseStarted).Should().Be("started");
        EmitDomainLifecycleEventActivity.StatusForEvent(IncidentEvents.ResponseResolved).Should().Be("success");
    }

    [Test]
    public void IsResumable_WithAReEntryNode_AndNoSuspendOfItsOwn()
    {
        typeof(IncidentResponseWorkflow).GetCustomAttribute<ResumeBehaviorAttribute>(inherit: false)!.Mode
            .Should().Be(ResumeMode.LatestStateReEntry);
        All().OfType<ComputeReEntryPositionActivity>().Should().ContainSingle();
        All().Where(a => a.GetType().Name.StartsWith("Wait", StringComparison.Ordinal)).Should().BeEmpty(
            "every wait (accept gates, the rollback approval) is inside a dispatched child");
    }

    [Test]
    public void IsNotADocumentProducer()
        => DocumentTypeRegistry.WorkflowInterfaces.Should().NotContain(i => i.WorkflowDefinitionId == IncidentResponseWorkflow.DefinitionId);

    [Test]
    public void EveryStage_GetsTheSameIncidentId()
    {
        foreach (var id in new[] { "DispatchDiagnosis", "DispatchResponsePlan", "DispatchPostmortem" })
        {
            var input = TaxonomyDriftBuildTests.MaterializeDispatchInput(nameof(IncidentResponseWorkflow), id);
            input.Should().NotBeNull(id);
            input!.Keys.Should().Contain(new[] { "incidentId", "repository", "tenantId", "acceptanceRulesJson" }, id);
        }
        TaxonomyDriftBuildTests.MaterializeDispatchInput(nameof(IncidentResponseWorkflow), "DispatchPostmortem")!
            .Keys.Should().Contain("rollbackSummary");
    }
}
