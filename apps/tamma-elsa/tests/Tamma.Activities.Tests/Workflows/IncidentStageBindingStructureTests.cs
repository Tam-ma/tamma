using System.Reflection;
using System.Text.Json;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Runtime.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.Documents;
using Tamma.Activities.Incidents;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 41-22 AC1 and AC5 — the three incident stages are thin lifecycle bindings in the 41-9
/// reference shape (<see cref="AdrAuthoringWorkflowStructureTests"/>, clause for clause):
/// one <c>document-lifecycle</c> dispatch, no <c>llm-call</c>, no <see cref="Finish"/>, no retry
/// plumbing, a declared feedback variable, a re-entry node, and a registry row.
/// </summary>
[TestFixture]
public class IncidentStageBindingStructureTests
{
    public sealed record Case(
        WorkflowBase Workflow, string DefinitionId, string Role, string Action, string DocumentType,
        string FeedbackVariable, string[] DeclaredVariables, string[] Fetches, DocumentTypeKey Produces,
        DocumentTypeKey[] Consumes, string[] Events)
    {
        public override string ToString() => DefinitionId;
    }

    public static IEnumerable<Case> Cases() =>
    [
        new(new IncidentDiagnosisWorkflow(), "incident-diagnosis", "devops", "incident-rootcause", "diagnosis",
            "telemetryContext", ["incidentJson", "telemetryContext", "recentChanges", "conventions"],
            ["FetchAmbiguityAssessment"], DocumentTypeKey.Diagnosis, [],
            [IncidentEvents.Diagnosis.Started, IncidentEvents.Diagnosis.Drafted, IncidentEvents.Diagnosis.Accepted, IncidentEvents.Diagnosis.Failed]),
        new(new IncidentResponsePlanWorkflow(), "incident-response-plan", "devops", "plan-incident-response", "plan",
            "contextFindings", ["workItemJson", "contextFindings", "conventions"],
            ["FetchAmbiguityAssessment", "FetchConsumedDiagnosis"], DocumentTypeKey.Plan, [DocumentTypeKey.Diagnosis],
            [IncidentEvents.Plan.Started, IncidentEvents.Plan.Drafted, IncidentEvents.Plan.Accepted, IncidentEvents.Plan.Failed]),
        new(new IncidentPostmortemWorkflow(), "incident-postmortem", "devops", "write-postmortem", "prose",
            "findings", ["workItemJson", "findings", "audience"],
            ["FetchAmbiguityAssessment", "FetchConsumedDiagnosis", "FetchConsumedPlan"], DocumentTypeKey.Prose,
            [DocumentTypeKey.Diagnosis, DocumentTypeKey.Plan],
            [IncidentEvents.Postmortem.Started, IncidentEvents.Postmortem.Drafted, IncidentEvents.Postmortem.Accepted, IncidentEvents.Postmortem.Failed]),
    ];

    private static List<IActivity> All(Case c)
        => StructureWalk.All(WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(c.Workflow)));

    [TestCaseSource(nameof(Cases))]
    public void BuildsWithTheDeclaredDefinitionId_AndThreadsTenantId(Case c)
    {
        var wf = WorkflowTestHelper.BuildWorkflow(c.Workflow);
        wf.Object.DefinitionId.Should().Be(c.DefinitionId);
        wf.Object.Variables.Any(v => v.Name == "TenantId").Should().BeTrue();
    }

    [TestCaseSource(nameof(Cases))]
    public void HasNoRetryPlumbingVariables(Case c)
    {
        var names = WorkflowTestHelper.BuildWorkflow(c.Workflow).Object.Variables.Select(v => v.Name ?? "").ToList();
        names.Should().NotContain(new[] { "ValidationErrors", "RetryCount", "MaxRetries" });
        names.Should().NotContain(n => n.EndsWith("Valid", StringComparison.Ordinal));
    }

    [TestCaseSource(nameof(Cases))]
    public void HasExactlyOneDispatch_TheLifecycle_AndNoLlmCall_NoFinish(Case c)
    {
        var dispatches = All(c).OfType<DispatchWorkflow>().ToList();
        dispatches.Select(d => d.Id).Should().Equal("DispatchLifecycle");
        StructureWalk.LiteralDefId(dispatches.Single()).Should().Be("document-lifecycle");
        All(c).OfType<Finish>().Should().BeEmpty("every exit is a typed lifecycle result");
    }

    [TestCaseSource(nameof(Cases))]
    public void TheDispatch_HandsTheCanonicalPair_TheType_AndADeclaredFeedbackVariable(Case c)
    {
        var workflowName = c.Workflow.GetType().Name;
        TaxonomyDriftBuildTests.ScanLifecycleBindingDispatches().Should().Contain(p =>
            p.Workflow == workflowName && p.DispatchId == "DispatchLifecycle" && p.Role == c.Role && p.Action == c.Action);

        var input = TaxonomyDriftBuildTests.MaterializeDispatchInput(workflowName, "DispatchLifecycle");
        input.Should().NotBeNull();
        (input!["documentType"] as string).Should().Be(c.DocumentType);
        (input["feedbackVariableName"] as string).Should().Be(c.FeedbackVariable);
        c.DeclaredVariables.Should().Contain(c.FeedbackVariable,
            "a repair note sent to an undeclared variable is dropped when the prompt renders (the 39-15 lesson)");

        var variables = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>((string)input["producerVariablesJson"])!;
        variables.Keys.Should().BeEquivalentTo(c.DeclaredVariables, "the stage fills exactly the variables its prompt declares");
    }

    [TestCaseSource(nameof(Cases))]
    public void TheDecisionWait_IsBounded_SoNoIncidentDocumentParksForever(Case c)
    {
        // Review M6: the lifecycle waits for a decision indefinitely unless the caller bounds it.
        var input = TaxonomyDriftBuildTests.MaterializeDispatchInput(c.Workflow.GetType().Name, "DispatchLifecycle");
        input!["decisionExpiryMinutes"].Should().Be(IncidentBindingHelper.DefaultDecisionExpiryMinutes);
        IncidentBindingHelper.DefaultDecisionExpiryMinutes.Should().BePositive();
    }

    [TestCase(null, IncidentBindingHelper.DefaultDecisionExpiryMinutes)]
    [TestCase("", IncidentBindingHelper.DefaultDecisionExpiryMinutes)]
    [TestCase("0", IncidentBindingHelper.DefaultDecisionExpiryMinutes)]
    [TestCase("-5", IncidentBindingHelper.DefaultDecisionExpiryMinutes)]
    [TestCase("abc", IncidentBindingHelper.DefaultDecisionExpiryMinutes)]
    [TestCase("90", 90)]
    public void ACallersWindow_IsUsed_OnlyWhenItIsAPositiveNumberOfMinutes(string? raw, int expected)
        => IncidentBindingHelper.ResolveDecisionExpiryMinutes(raw).Should().Be(expected);

    [TestCaseSource(nameof(Cases))]
    public void ReadsItsConsumedDocuments_AndTheAmbiguityAssessment(Case c)
        => All(c).OfType<FetchLatestAcceptedDocumentActivity>().Select(a => a.Id)
            .Should().BeEquivalentTo(c.Fetches);

    [TestCaseSource(nameof(Cases))]
    public void IsResumable_WithAReEntryNode_AndNoSuspendOfItsOwn(Case c)
    {
        c.Workflow.GetType().GetCustomAttribute<ResumeBehaviorAttribute>(inherit: false)!.Mode
            .Should().Be(ResumeMode.LatestStateReEntry);
        All(c).OfType<ComputeReEntryPositionActivity>().Should().ContainSingle();
        All(c).Where(a => a.GetType().Name.StartsWith("Wait", StringComparison.Ordinal)).Should().BeEmpty(
            "the accept gate suspends inside the dispatched document-lifecycle child");
    }

    [TestCaseSource(nameof(Cases))]
    public void RoutesOnlyOnTypedLifecycleValues_AndEmitsItsFourEvents_WithALoudFailure(Case c)
    {
        All(c).OfType<FlowDecision>().Select(d => d.Id)
            .Should().BeEquivalentTo(new[] { "DocumentAccepted", "DocumentDrafted", "FreshRun" });
        var emitted = All(c).OfType<EmitDomainLifecycleEventActivity>().ToList();
        emitted.Should().HaveCount(4);
        EmitDomainLifecycleEventActivity.StatusForEvent(c.Events[0]).Should().Be("started");
        EmitDomainLifecycleEventActivity.StatusForEvent(c.Events[1]).Should().Be("success");
        EmitDomainLifecycleEventActivity.StatusForEvent(c.Events[2]).Should().Be("success");
        EmitDomainLifecycleEventActivity.StatusForEvent(c.Events[3]).Should().Be("error");
    }

    [TestCaseSource(nameof(Cases))]
    public void TheRegistry_DeclaresItsProducingEdge(Case c)
    {
        var edge = DocumentTypeRegistry.WorkflowInterfaces.Single(i => i.WorkflowDefinitionId == c.DefinitionId);
        edge.Produces.Should().Be(c.Produces);
        edge.Consumes.Should().BeEquivalentTo(c.Consumes);
        edge.Provisional.Should().BeFalse();
    }

    [Test]
    public void ThePostmortem_IsProse_KindPostmortem_ForEngineering()
    {
        var input = TaxonomyDriftBuildTests.MaterializeDispatchInput(nameof(IncidentPostmortemWorkflow), "DispatchLifecycle");
        var variables = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>((string)input!["producerVariablesJson"])!;
        variables["audience"].GetString().Should().Be("engineering");
        DocumentTypeRegistry.All.Should().NotContain(t => t.Key == "postmortem",
            "the postmortem rides 41-1c's prose type with kind=postmortem; no new document type");
    }

    [Test]
    public void EachStage_KeysItsLifecycleOnItsOwnScope()
    {
        // The plan and the postmortem share their types with other producers on the same issue;
        // the 39-11 latest-accepted read has no producer filter, so each stage needs its own scope.
        new[]
        {
            IncidentDiagnosisWorkflow.Spec.Scope, IncidentResponsePlanWorkflow.Spec.Scope, IncidentPostmortemWorkflow.Spec.Scope,
        }.Should().OnlyHaveUniqueItems().And.NotContain("adr");
    }
}
