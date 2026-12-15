using System;
using System.Linq;
using System.Reflection;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Runtime.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.Documents;
using Tamma.Api.Services.Agents;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 41-13 — structure pins for <see cref="TestPlanAuthoringWorkflow"/>, a thin binding over
/// <c>document-lifecycle</c> that produces a <c>test-plan</c> from the
/// <c>(tester, plan-test-strategy)</c> cell. Clause for clause the epic-41 rule 1 (a)–(f) set, in
/// the shape of <see cref="AcceptanceCriteriaAuthoringWorkflowStructureTests"/>.
/// </summary>
[TestFixture]
public class TestPlanAuthoringWorkflowStructureTests
{
    private const string Workflow = "TestPlanAuthoringWorkflow";

    private static Flowchart Flowchart()
        => WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(new TestPlanAuthoringWorkflow()));

    private static System.Collections.Generic.List<IActivity> AllActivities() => StructureWalk.All(Flowchart());

    private static System.Collections.Generic.IDictionary<string, object> DispatchInput()
    {
        var input = TaxonomyDriftBuildTests.MaterializeDispatchInput(Workflow, "DispatchLifecycle");
        input.Should().NotBeNull();
        return input!;
    }

    [Test]
    public void Workflow_BuildsWithoutError()
        => ((Action)(() => WorkflowTestHelper.BuildWorkflow(new TestPlanAuthoringWorkflow()))).Should().NotThrow();

    [Test]
    public void Workflow_HasTheDeclaredDefinitionId()
        => WorkflowTestHelper.BuildWorkflow(new TestPlanAuthoringWorkflow()).Object.DefinitionId
            .Should().Be(TestPlanAuthoringWorkflow.DefinitionId).And.Be("test-plan-authoring",
                "not 'test-plan', so it never reads as the document-type wire");

    [Test]
    public void Workflow_ThreadsTenantId()
        => WorkflowTestHelper.BuildWorkflow(new TestPlanAuthoringWorkflow()).Object.Variables
            .Any(v => v.Name == "TenantId").Should().BeTrue();

    [Test]
    public void Workflow_HasNoRetryPlumbingVariables()
    {
        // Clause (d) — validation and repair live in the lifecycle, not here.
        var names = WorkflowTestHelper.BuildWorkflow(new TestPlanAuthoringWorkflow())
            .Object.Variables.Select(v => v.Name ?? "").ToList();
        names.Should().NotContain("ValidationErrors");
        names.Should().NotContain("RetryCount");
        names.Should().NotContain("MaxRetries");
        names.Should().NotContain(n => n.EndsWith("Valid", StringComparison.Ordinal));
    }

    [Test]
    public void Workflow_HasExactlyOneDispatch_Lifecycle_NoLlmCall()
    {
        // Clauses (a) + (b).
        AllActivities().OfType<DispatchWorkflow>().Select(d => d.Id)
            .Should().BeEquivalentTo(new[] { "DispatchLifecycle" });
        AllActivities().OfType<DispatchWorkflow>()
            .Where(d => StructureWalk.LiteralDefId(d) == "llm-call").Should().BeEmpty();
        StructureWalk.LiteralDefId(AllActivities().OfType<DispatchWorkflow>().Single())
            .Should().Be("document-lifecycle");
    }

    [Test]
    public void Workflow_HasNoFinishActivity()
        => AllActivities().OfType<Finish>().Should().BeEmpty(
            "clause (c) — every non-accepted exit is a typed lifecycle outcome, never a bespoke terminal");

    [Test]
    public void DispatchLifecycle_HandsTheCanonicalPair_TheTestPlanType_AndADeclaredCarrier()
    {
        // Clause (e).
        TaxonomyDriftBuildTests.ScanLifecycleBindingDispatches().Should().Contain(p =>
            p.Workflow == Workflow && p.DispatchId == "DispatchLifecycle" &&
            p.Role == AgentRole.Tester.ToWire() && p.Action == AgentAction.PlanTestStrategy.ToWire());

        var input = DispatchInput();
        (input["documentType"] as string).Should().Be("test-plan");
        (input["feedbackVariableName"] as string).Should().Be("contextFindings",
            "repair and revise notes must land in a carrier plan-test-strategy.md declares");
    }

    [Test]
    public void DispatchLifecycle_HandsTheTraceContext_TheParent_AndTheSession()
    {
        var input = DispatchInput();
        input.Should().ContainKey("validationContextJson",
            "AC2 — the accepted criteria reach TestPlanDocumentType.ValidateWithContext through the lifecycle");
        input.Should().ContainKey("parentDocumentId", "the draft row carries the lineage edge, not only the output");
        input.Should().ContainKey("sessionId");
        AllActivities().OfType<SetOutput>().Select(a => a.Id)
            .Should().Contain(new[] { "OutputSessionId", "OutputParentDocumentId", "OutputTestPlan" });
    }

    [Test]
    public void DispatchLifecycle_BoundsTheDecisionWait_ByDefault()
    {
        // A person accepts the plan at 70–84 autonomy; that wait must end. With no caller window
        // the lifecycle gets the shared 24-hour default, never 0 ("no limit").
        DispatchInput()["decisionExpiryMinutes"].Should().Be(LifecycleBindingHelper.DefaultDecisionExpiryMinutes);
        LifecycleBindingHelper.DefaultDecisionExpiryMinutes.Should().BePositive();
    }

    [Test]
    public void Workflow_CarriesTheReEntryAndTheConsumedDocumentFetches()
    {
        AllActivities().OfType<ComputeReEntryPositionActivity>().Should().ContainSingle();
        AllActivities().OfType<FetchLatestAcceptedDocumentActivity>().Select(a => a.Id)
            .Should().BeEquivalentTo(
                new[] { "FetchAmbiguityAssessment", "FetchConsumedAcceptanceCriteria", "FetchConsumedFindings" });
    }

    [Test]
    public void Workflow_DeclaresLatestStateReEntry()
    {
        // AC4 — a thin binding owns no bookmark; the accept gate suspends in the lifecycle child.
        var decl = typeof(TestPlanAuthoringWorkflow).GetCustomAttribute<ResumeBehaviorAttribute>(inherit: false);
        decl.Should().NotBeNull();
        decl!.Mode.Should().Be(ResumeMode.LatestStateReEntry);
    }

    [Test]
    public void Workflow_HasNoBookmarkSuspendActivity()
        => AllActivities().Where(a => a.GetType().Name.StartsWith("Wait", StringComparison.Ordinal))
            .Should().BeEmpty("the accept-gate suspend is inside the dispatched document-lifecycle child");

    [Test]
    public void Workflow_RoutesOnlyTypedLifecycleValues()
        => AllActivities().OfType<FlowDecision>().Select(d => d.Id)
            .Should().BeEquivalentTo(new[] { "CoverageCheckable", "CriteriaAbsent", "DocumentDrafted", "FreshRun", "InputsValid", "LifecycleAccepted" },
                "InputsValid (review F5) and the two coverage gates (review F2/F3) route typed checks, not parsed output");

    [Test]
    public void Workflow_EmitsTheFourMemberFamily_WithALoudFailure()
    {
        AllActivities().OfType<EmitDomainLifecycleEventActivity>().Select(a => a.Id)
            .Should().BeEquivalentTo(new[]
            {
                "EmitTestPlanStarted", "EmitTestPlanDrafted", "EmitTestPlanAccepted", "EmitTestPlanFailed",
                "EmitCoverageCheckSkipped",
            });

        TestPlanEvents.Started.Should().Be("TEST_PLAN.AUTHORING.STARTED");
        TestPlanEvents.CoverageCheckSkipped.Should().Be("TEST_PLAN.AUTHORING.COVERAGE_CHECK_SKIPPED");
        EmitDomainLifecycleEventActivity.StatusForEvent(TestPlanEvents.Failed).Should().Be("error",
            "a non-accepted exit must be a loud error row, never a false success");
        EmitDomainLifecycleEventActivity.StatusForEvent(TestPlanEvents.Started).Should().Be("started");
        EmitDomainLifecycleEventActivity.StatusForEvent(TestPlanEvents.Accepted).Should().Be("success");
    }

    [Test]
    public void EveryPathThatDispatches_ReadsTheConsumedDocuments()
    {
        // Review F1: the re-entry path (FreshRun = False) skipped the criteria read, so a revision
        // made after a crash was checked without its coverage context. Both FreshRun exits must
        // lead to the criteria fetch; only STARTED is fresh-run only.
        var connections = Flowchart().Connections;
        connections.Should().Contain(c => c.Source.Activity.Id == "FreshRun" && c.Source.Port == "False"
                                          && c.Target.Activity.Id == "FetchConsumedAcceptanceCriteria");
        connections.Should().Contain(c => c.Source.Activity.Id == "EmitTestPlanStarted"
                                          && c.Target.Activity.Id == "FetchConsumedAcceptanceCriteria");
        connections.Should().NotContain(c => c.Source.Activity.Id == "FreshRun"
                                             && c.Target.Activity.Id == "FetchAmbiguityAssessment");
    }

    [Test]
    public void TheCell_IsReadOnly_AndDeclaresNoTools()
    {
        // Review F7: plan-test-strategy is a read-only step (ActionCatalog) and issue text reaches
        // this prompt, so the template declares no tools.
        var template = Tamma.Api.Auth.SystemPrompts.GetRoleAction("tester", "plan-test-strategy");
        template.Should().NotBeNull();
        template!.EnableTools.Should().BeFalse();
        template.Version.Should().Be(4);
    }

    [Test]
    public void Registry_DeclaresTheProducingEdge()
    {
        // Clause (f).
        var edge = DocumentTypeRegistry.WorkflowInterfaces
            .Single(i => i.WorkflowDefinitionId == "test-plan-authoring");
        edge.Produces.Should().Be(DocumentTypeKey.TestPlan);
        edge.Consumes.Should().BeEquivalentTo(new[] { DocumentTypeKey.AcceptanceCriteria, DocumentTypeKey.Findings });
        edge.Provisional.Should().BeFalse();
    }
}
