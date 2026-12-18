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
/// Story 41-19 — structure pins for <see cref="ThreatModelWorkflow"/>, a thin binding over
/// <c>document-lifecycle</c> that produces a <c>threat-model</c> document from the
/// <c>(security, threat-model)</c> cell. Clause for clause the epic-41 rule 1 (a)–(f) set.
/// </summary>
[TestFixture]
public class ThreatModelWorkflowStructureTests
{
    private const string Workflow = "ThreatModelWorkflow";

    private static Flowchart Flowchart()
        => WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(new ThreatModelWorkflow()));

    private static System.Collections.Generic.List<IActivity> AllActivities() => StructureWalk.All(Flowchart());

    private static System.Collections.Generic.IDictionary<string, object> DispatchInput()
    {
        var input = TaxonomyDriftBuildTests.MaterializeDispatchInput(Workflow, "DispatchLifecycle");
        input.Should().NotBeNull();
        return input!;
    }

    [Test]
    public void Workflow_BuildsWithoutError()
        => ((Action)(() => WorkflowTestHelper.BuildWorkflow(new ThreatModelWorkflow()))).Should().NotThrow();

    [Test]
    public void Workflow_HasTheDeclaredDefinitionId()
        => WorkflowTestHelper.BuildWorkflow(new ThreatModelWorkflow()).Object.DefinitionId
            .Should().Be(ThreatModelWorkflow.DefinitionId).And.Be("threat-model");

    [Test]
    public void Workflow_ThreadsTenantId()
        => WorkflowTestHelper.BuildWorkflow(new ThreatModelWorkflow()).Object.Variables
            .Any(v => v.Name == "TenantId").Should().BeTrue();

    [Test]
    public void Workflow_HasNoRetryPlumbingVariables()
    {
        var names = WorkflowTestHelper.BuildWorkflow(new ThreatModelWorkflow())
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
    public void DispatchLifecycle_HandsTheCanonicalPair_TheThreatModelType_AndADeclaredCarrier()
    {
        TaxonomyDriftBuildTests.ScanLifecycleBindingDispatches().Should().Contain(p =>
            p.Workflow == Workflow && p.DispatchId == "DispatchLifecycle" &&
            p.Role == AgentRole.Security.ToWire() && p.Action == AgentAction.ThreatModel.ToWire());

        var input = DispatchInput();
        (input["documentType"] as string).Should().Be("threat-model");
        (input["feedbackVariableName"] as string).Should().Be("contextFindings",
            "repair and revise notes must land in a carrier threat-model.md declares");
        input.Should().NotContainKey("producerEnableTools",
            "the model may credit only the plan's own mitigations, so its producer runs with tools off");
    }

    [Test]
    public void DispatchLifecycle_HandsTheParent_TheSession_AndABoundedWait()
    {
        var input = DispatchInput();
        input.Should().ContainKey("parentDocumentId");
        input.Should().ContainKey("sessionId");
        input["decisionExpiryMinutes"].Should().Be(LifecycleBindingHelper.DefaultDecisionExpiryMinutes,
            "a person must accept a model with open high risk; the wait must end");
        AllActivities().OfType<SetOutput>().Select(a => a.Id)
            .Should().Contain(new[]
            {
                "OutputSessionId", "OutputParentDocumentId", "OutputThreatModel", "OutputOpenHighRiskCount",
            });
    }

    [Test]
    public void Workflow_CarriesTheReEntryAndTheConsumedDocumentFetches()
    {
        AllActivities().OfType<ComputeReEntryPositionActivity>().Should().ContainSingle();
        AllActivities().OfType<FetchLatestAcceptedDocumentActivity>().Select(a => a.Id)
            .Should().BeEquivalentTo(
                new[] { "FetchAmbiguityAssessment", "FetchConsumedDesign", "FetchConsumedPlan" });
    }

    [Test]
    public void Workflow_DeclaresLatestStateReEntry()
    {
        // AC4 — a thin binding owns no bookmark; the accept gate suspends in the lifecycle child.
        var decl = typeof(ThreatModelWorkflow).GetCustomAttribute<ResumeBehaviorAttribute>(inherit: false);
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
                "nothing routes on the model's output; the person-required rule lives in the lifecycle's clamp");

    [Test]
    public void Workflow_EmitsTheThreatModelFamily_WithALoudFailure()
    {
        AllActivities().OfType<EmitDomainLifecycleEventActivity>().Select(a => a.Id)
            .Should().BeEquivalentTo(new[]
            {
                "EmitThreatModelStarted", "EmitThreatModelDrafted", "EmitThreatModelAccepted", "EmitThreatModelFailed",
            });

        ThreatModelEvents.Started.Should().Be("THREAT_MODEL.AUTHORING.STARTED");
        ThreatModelEvents.Drafted.Should().Be("THREAT_MODEL.AUTHORING.DRAFTED");
        ThreatModelEvents.Accepted.Should().Be("THREAT_MODEL.AUTHORING.ACCEPTED");
        EmitDomainLifecycleEventActivity.StatusForEvent(ThreatModelEvents.Failed).Should().Be("error");
        EmitDomainLifecycleEventActivity.StatusForEvent(ThreatModelEvents.Started).Should().Be("started");
        EmitDomainLifecycleEventActivity.StatusForEvent(ThreatModelEvents.Accepted).Should().Be("success");
    }

    [Test]
    public void TheTemplate_KeepsToolsOff_AndDeclaresEveryVariableTheBindingSends()
    {
        var template = Tamma.Api.Auth.SystemPrompts.GetRoleAction(
            AgentRole.Security.ToWire(), AgentAction.ThreatModel.ToWire());

        template.Should().NotBeNull();
        template!.EnableTools.Should().BeFalse("the template is what keeps this cell's tools off");
        template.Variables.Should().Contain(new[] { "workItemJson", "planJson", "contextFindings", "conventions" },
            "every producer variable the binding sends must be declared, or it is dropped at render");
        template.Template.Should().Contain("{{contextFindings}}")
            .And.Contain("credit no mitigation that the inputs do not state");
    }

    [Test]
    public void EveryPathThatDispatches_ReadsTheConsumedDocuments()
    {
        var connections = Flowchart().Connections;
        connections.Should().Contain(c => c.Source.Activity.Id == "FreshRun" && c.Source.Port == "False"
                                          && c.Target.Activity.Id == "FetchConsumedPlan");
        connections.Should().Contain(c => c.Source.Activity.Id == "EmitThreatModelStarted"
                                          && c.Target.Activity.Id == "FetchConsumedPlan");
        connections.Should().Contain(c => c.Source.Activity.Id == "ConsumedReadable" && c.Source.Port == "False"
                                          && c.Target.Activity.Id == "EmitThreatModelFailed");
        connections.Should().NotContain(c => c.Source.Activity.Id == "FreshRun"
                                             && c.Target.Activity.Id == "FetchAmbiguityAssessment");
    }

    [Test]
    public void AWorkflowWithoutAVerifiedTenant_GoesStraightToTheLoudFailure()
    {
        var connections = Flowchart().Connections;
        connections.Should().Contain(c => c.Source.Activity.Id == "ReadInputs" && c.Target.Activity.Id == "InputsValid");
        connections.Should().Contain(c => c.Source.Activity.Id == "InputsValid" && c.Source.Port == "False"
                                          && c.Target.Activity.Id == "EmitThreatModelFailed");
    }

    [Test]
    public void Registry_DeclaresTheProducingEdge()
    {
        var edge = DocumentTypeRegistry.WorkflowInterfaces
            .Single(i => i.WorkflowDefinitionId == "threat-model");
        edge.Produces.Should().Be(DocumentTypeKey.ThreatModel);
        edge.Consumes.Should().BeEquivalentTo(new[] { DocumentTypeKey.Plan, DocumentTypeKey.Design });
        edge.Provisional.Should().BeFalse();
    }
}
