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
/// Story 41-14 — structure pins for <see cref="ExploratoryCharterWorkflow"/>, a thin binding over
/// <c>document-lifecycle</c> that produces an exploratory-testing charter as a <c>findings</c>
/// document from the <c>(tester, exploratory-test)</c> cell. Clause for clause the epic-41 rule 1
/// (a)–(f) set.
/// </summary>
[TestFixture]
public class ExploratoryCharterWorkflowStructureTests
{
    private const string Workflow = "ExploratoryCharterWorkflow";

    private static Flowchart Flowchart()
        => WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(new ExploratoryCharterWorkflow()));

    private static System.Collections.Generic.List<IActivity> AllActivities() => StructureWalk.All(Flowchart());

    private static System.Collections.Generic.IDictionary<string, object> DispatchInput()
    {
        var input = TaxonomyDriftBuildTests.MaterializeDispatchInput(Workflow, "DispatchLifecycle");
        input.Should().NotBeNull();
        return input!;
    }

    [Test]
    public void Workflow_BuildsWithoutError()
        => ((Action)(() => WorkflowTestHelper.BuildWorkflow(new ExploratoryCharterWorkflow()))).Should().NotThrow();

    [Test]
    public void Workflow_HasTheDeclaredDefinitionId()
        => WorkflowTestHelper.BuildWorkflow(new ExploratoryCharterWorkflow()).Object.DefinitionId
            .Should().Be(ExploratoryCharterWorkflow.DefinitionId).And.Be("exploratory-charter");

    [Test]
    public void Workflow_ThreadsTenantId()
        => WorkflowTestHelper.BuildWorkflow(new ExploratoryCharterWorkflow()).Object.Variables
            .Any(v => v.Name == "TenantId").Should().BeTrue();

    [Test]
    public void Workflow_HasNoRetryPlumbingVariables()
    {
        var names = WorkflowTestHelper.BuildWorkflow(new ExploratoryCharterWorkflow())
            .Object.Variables.Select(v => v.Name ?? "").ToList();
        names.Should().NotContain("ValidationErrors");
        names.Should().NotContain("RetryCount");
        names.Should().NotContain("MaxRetries");
        names.Should().NotContain(n => n.EndsWith("Valid", StringComparison.Ordinal));
    }

    [Test]
    public void Workflow_HasExactlyOneDispatch_Lifecycle_NoLlmCall()
    {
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
    public void DispatchLifecycle_HandsTheCanonicalPair_TheFindingsType_AndADeclaredCarrier()
    {
        TaxonomyDriftBuildTests.ScanLifecycleBindingDispatches().Should().Contain(p =>
            p.Workflow == Workflow && p.DispatchId == "DispatchLifecycle" &&
            p.Role == AgentRole.Tester.ToWire() && p.Action == AgentAction.ExploratoryTest.ToWire());

        var input = DispatchInput();
        (input["documentType"] as string).Should().Be("findings");
        (input["feedbackVariableName"] as string).Should().Be("contextFindings",
            "repair and revise notes must land in a carrier exploratory-test.md declares");
    }

    // The producer-scoped issue id ({issueId}#exploratory-charter) is set by Read Inputs, which this
    // static probe does not run; ExploratoryCharterExecutionTests asserts it on every model call.

    [Test]
    public void DispatchLifecycle_HandsTheParent_TheSession_AndABoundedWait()
    {
        var input = DispatchInput();
        input.Should().ContainKey("parentDocumentId");
        input.Should().ContainKey("sessionId");
        input["decisionExpiryMinutes"].Should().Be(LifecycleBindingHelper.DefaultDecisionExpiryMinutes,
            "a person accepts the charter at 70–84 autonomy; the wait must end");
        AllActivities().OfType<SetOutput>().Select(a => a.Id)
            .Should().Contain(new[] { "OutputSessionId", "OutputParentDocumentId", "OutputCharter" });
    }

    [Test]
    public void Workflow_CarriesTheReEntryAndTheConsumedDocumentFetches()
    {
        AllActivities().OfType<ComputeReEntryPositionActivity>().Should().ContainSingle();
        AllActivities().OfType<FetchLatestAcceptedDocumentActivity>().Select(a => a.Id)
            .Should().BeEquivalentTo(
                new[] { "FetchAmbiguityAssessment", "FetchConsumedAcceptanceCriteria", "FetchConsumedTestPlan" });
    }

    [Test]
    public void Workflow_DeclaresLatestStateReEntry()
    {
        // AC3 — a thin binding owns no bookmark; the accept gate suspends in the lifecycle child.
        var decl = typeof(ExploratoryCharterWorkflow).GetCustomAttribute<ResumeBehaviorAttribute>(inherit: false);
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
            .Should().BeEquivalentTo(new[] { "ConsumedReadable", "DocumentDrafted", "FreshRun", "InputsValid", "LifecycleAccepted" },
                "InputsValid and ConsumedReadable route typed checks (review), not parsed output");

    [Test]
    public void Workflow_EmitsTheCharterFamily_WithALoudFailure()
    {
        AllActivities().OfType<EmitDomainLifecycleEventActivity>().Select(a => a.Id)
            .Should().BeEquivalentTo(new[]
            {
                "EmitCharterStarted", "EmitCharterDrafted", "EmitCharterAccepted", "EmitCharterFailed",
            });

        ExploratoryCharterEvents.Started.Should().Be("EXPLORATORY.CHARTER.STARTED");
        EmitDomainLifecycleEventActivity.StatusForEvent(ExploratoryCharterEvents.Failed).Should().Be("error");
        EmitDomainLifecycleEventActivity.StatusForEvent(ExploratoryCharterEvents.Started).Should().Be("started");
        EmitDomainLifecycleEventActivity.StatusForEvent(ExploratoryCharterEvents.Accepted).Should().Be("success");
    }

    [Test]
    public void TheCell_AsksForACharterOnly_NeverForSessionResults()
    {
        // This cell has tools off twice over: the template says so, and the binding does not opt in
        // to producer tools (ProducerToolsOptInTests). Without tools the cell cannot
        // exercise the system, so a reply that reported observations would be made up; the
        // template must say so, and must not claim tools.
        var template = Tamma.Api.Auth.SystemPrompts.GetRoleAction(
            AgentRole.Tester.ToWire(), AgentAction.ExploratoryTest.ToWire());

        template.Should().NotBeNull();
        template!.EnableTools.Should().BeFalse("the template is what keeps this cell's tools off");
        template.Template.Should().Contain("No session has been run")
            .And.Contain("do not report results, observations or defects")
            .And.Contain("Charter only: no session has been run.");
        template.Variables.Should().Contain(new[] { "workItemJson", "testTarget", "contextFindings", "conventions" },
            "every producer variable the binding sends must be declared, or it is dropped at render");
    }

    [Test]
    public void EveryPathThatDispatches_ReadsTheConsumedDocuments()
    {
        // Review: the re-entry path (FreshRun = False) skipped the test-plan and criteria reads, so a
        // revision after a crash lost its context and its lineage parent. Both FreshRun exits lead to
        // the test-plan fetch; only STARTED is fresh-run only.
        var connections = Flowchart().Connections;
        connections.Should().Contain(c => c.Source.Activity.Id == "FreshRun" && c.Source.Port == "False"
                                          && c.Target.Activity.Id == "FetchConsumedTestPlan");
        connections.Should().Contain(c => c.Source.Activity.Id == "EmitCharterStarted"
                                          && c.Target.Activity.Id == "FetchConsumedTestPlan");
        connections.Should().NotContain(c => c.Source.Activity.Id == "FreshRun"
                                             && c.Target.Activity.Id == "FetchAmbiguityAssessment");
    }

    [Test]
    public void AWorkflowWithoutAVerifiedTenant_GoesStraightToTheLoudFailure()
    {
        var connections = Flowchart().Connections;
        connections.Should().Contain(c => c.Source.Activity.Id == "ReadInputs" && c.Target.Activity.Id == "InputsValid");
        connections.Should().Contain(c => c.Source.Activity.Id == "InputsValid" && c.Source.Port == "False"
                                          && c.Target.Activity.Id == "EmitCharterFailed");
    }

    [Test]
    public void Registry_DeclaresTheProducingEdge()
    {
        var edge = DocumentTypeRegistry.WorkflowInterfaces
            .Single(i => i.WorkflowDefinitionId == "exploratory-charter");
        edge.Produces.Should().Be(DocumentTypeKey.Findings);
        edge.Consumes.Should().BeEquivalentTo(new[] { DocumentTypeKey.TestPlan, DocumentTypeKey.AcceptanceCriteria });
        edge.Provisional.Should().BeFalse();
    }
}
