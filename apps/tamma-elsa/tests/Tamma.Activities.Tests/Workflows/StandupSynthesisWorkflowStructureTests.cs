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
using Tamma.Activities.Standup;
using Tamma.Api.Services.Agents;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 41-7 — structure pins for <see cref="StandupSynthesisWorkflow"/>, a thin binding over
/// <c>document-lifecycle</c> that turns a window of team events into a <c>findings</c> digest from the
/// <c>(scrum_master, synthesize-standup)</c> cell.
/// </summary>
[TestFixture]
public class StandupSynthesisWorkflowStructureTests
{
    private const string Workflow = "StandupSynthesisWorkflow";

    private static Flowchart Flowchart()
        => WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(new StandupSynthesisWorkflow()));

    private static System.Collections.Generic.List<IActivity> AllActivities() => StructureWalk.All(Flowchart());

    private static System.Collections.Generic.IDictionary<string, object> DispatchInput()
    {
        var input = TaxonomyDriftBuildTests.MaterializeDispatchInput(Workflow, "DispatchLifecycle");
        input.Should().NotBeNull();
        return input!;
    }

    private static bool Edge(string from, string port, string to)
        => Flowchart().Connections.Any(c => c.Source.Activity.Id == from
                                            && (port.Length == 0 || c.Source.Port == port)
                                            && c.Target.Activity.Id == to);

    [Test]
    public void Workflow_HasTheDeclaredDefinitionId()
        => WorkflowTestHelper.BuildWorkflow(new StandupSynthesisWorkflow()).Object.DefinitionId
            .Should().Be(StandupSynthesisWorkflow.DefinitionId).And.Be("standup-synthesis");

    [Test]
    public void Workflow_ThreadsTenantId()
        => WorkflowTestHelper.BuildWorkflow(new StandupSynthesisWorkflow()).Object.Variables
            .Any(v => v.Name == "TenantId").Should().BeTrue();

    [Test]
    public void Workflow_HasExactlyOneDispatch_Lifecycle_NoLlmCall_NoFinish()
    {
        StructureWalk.LiteralDefId(AllActivities().OfType<DispatchWorkflow>().Should().ContainSingle().Subject)
            .Should().Be("document-lifecycle");
        AllActivities().OfType<Finish>().Should().BeEmpty();
    }

    [Test]
    public void Workflow_DeclaresLatestStateReEntry_AndOwnsNoBookmark()
    {
        typeof(StandupSynthesisWorkflow).GetCustomAttribute<ResumeBehaviorAttribute>(inherit: false)!
            .Mode.Should().Be(ResumeMode.LatestStateReEntry);
        AllActivities().OfType<ComputeReEntryPositionActivity>().Should().ContainSingle();
        AllActivities().Where(a => a.GetType().Name.StartsWith("Wait", StringComparison.Ordinal)).Should().BeEmpty();
    }

    [Test]
    public void DispatchLifecycle_HandsTheCanonicalPair_TheFindingsType_TheCarrier_AndTheEvidence()
    {
        TaxonomyDriftBuildTests.ScanLifecycleBindingDispatches().Should().Contain(p =>
            p.Workflow == Workflow && p.DispatchId == "DispatchLifecycle" &&
            p.Role == AgentRole.ScrumMaster.ToWire() && p.Action == AgentAction.SynthesizeStandup.ToWire());

        var input = DispatchInput();
        (input["documentType"] as string).Should().Be("findings");
        (input["feedbackVariableName"] as string).Should().Be("repairNotes",
            "repair notes (an unanchored citation, an unknown role) must land in a carrier the template declares");
        input.Should().ContainKey("validationContextJson",
            "the window's event ids are what ValidateWithContext checks every citation against");
        input["decisionExpiryMinutes"].Should().Be(LifecycleBindingHelper.DefaultDecisionExpiryMinutes);
        input.Should().ContainKey("sessionId");
    }

    [Test]
    public void TheTemplate_DeclaresEveryVariableTheBindingSends()
    {
        var template = Tamma.Api.Auth.SystemPrompts.GetRoleAction(
            AgentRole.ScrumMaster.ToWire(), AgentAction.SynthesizeStandup.ToWire());

        template.Should().NotBeNull();
        template!.EnableTools.Should().BeFalse("the digest is written from the events it is given");
        template.Variables.Should().Contain(new[] { "eventWindowJson", "sprintPlanJson", "previousDigest", "repairNotes" });
        template.Template.Should().Contain("{{repairNotes}}")
            .And.Contain("eventId")
            .And.Contain("owningRole")
            .And.NotContain("cites the window", "a finding must cite an event, not the window as a whole");
    }

    [Test]
    public void Workflow_RoutesOnlyTypedValues()
        => AllActivities().OfType<FlowDecision>().Select(d => d.Id).Should().BeEquivalentTo(new[]
        {
            "InputsValid", "ReEntryReadOk", "FreshRun", "OpenDecisionReadOk", "DecisionPending",
            "AlreadyAccepted", "WindowReadOk", "WindowHasMaterial", "LifecycleAccepted", "NewlyAccepted",
        });

    [Test]
    public void Workflow_EmitsTheStandupFamily_WithALoudFailure()
    {
        AllActivities().OfType<EmitDomainLifecycleEventActivity>().Select(a => a.Id).Should().BeEquivalentTo(new[]
        {
            "EmitStandupStarted", "EmitStandupSkipped", "EmitStandupPending", "EmitStandupDigest", "EmitStandupFailed",
        });
        AllActivities().OfType<EmitStandupBlockersActivity>().Should().ContainSingle();
        EmitDomainLifecycleEventActivity.StatusForEvent(StandupEvents.Failed).Should().Be("error");
        EmitDomainLifecycleEventActivity.StatusForEvent(StandupEvents.Started).Should().Be("started");
    }

    [Test]
    public void AnEmptyWindow_IsSkipped_BeforeTheLifecycle()
    {
        Edge("WindowHasMaterial", "False", "EmitStandupSkipped").Should().BeTrue();
        Edge("EmitStandupSkipped", "", "ExposeOutput").Should().BeTrue();
        Edge("WindowHasMaterial", "True", "FetchPreviousDigest").Should().BeTrue();
    }

    [Test]
    public void AFailedWindowRead_OrAMissingInput_GoesToTheLoudFailure()
    {
        Edge("WindowReadOk", "False", "EmitStandupFailed").Should().BeTrue();
        Edge("InputsValid", "False", "EmitStandupFailed").Should().BeTrue();
        Edge("LifecycleAccepted", "False", "EmitStandupFailed").Should().BeTrue();
        Edge("ReEntryReadOk", "False", "RecordReEntryReadFailure").Should().BeTrue();
        Edge("RecordReEntryReadFailure", "", "EmitStandupFailed").Should().BeTrue();
        Edge("OpenDecisionReadOk", "False", "RecordOpenDecisionReadFailure").Should().BeTrue();
        Edge("RecordOpenDecisionReadFailure", "", "EmitStandupFailed").Should().BeTrue();
    }

    [Test]
    public void AFreshRun_ChecksForAPendingDigest_BeforeItStarts()
    {
        // Review of #757: a re-run while the first digest waits for a decision writes nothing.
        Edge("FreshRun", "True", "FindOpenDecision").Should().BeTrue();
        Edge("DecisionPending", "True", "RecordPending").Should().BeTrue();
        Edge("EmitStandupPending", "", "ExposeOutput").Should().BeTrue();
        Edge("DecisionPending", "False", "EmitStandupStarted").Should().BeTrue();
    }

    [Test]
    public void AnAlreadyAcceptedWindow_IsReRead_AndEmitsNothingAgain()
    {
        // AC1 — the same window is the same digest. The accepted one is re-read from the stored copy
        // (no window read, no second lifecycle run) and its blockers are not flagged a second time.
        Edge("AlreadyAccepted", "True", "ReadAcceptedDigest").Should().BeTrue();
        Edge("ReadAcceptedDigest", "", "LifecycleAccepted").Should().BeTrue();
        Edge("AlreadyAccepted", "False", "FetchEventWindow").Should().BeTrue();
        Edge("NewlyAccepted", "False", "ExposeOutput").Should().BeTrue();
        Edge("NewlyAccepted", "True", "EmitStandupBlockers").Should().BeTrue();
        Edge("EmitStandupBlockers", "", "EmitStandupDigest").Should().BeTrue();
    }

    [Test]
    public void NothingIsPublished_TheDigestAndTheEventsAreTheOutput()
    {
        // AC4c — the stories' delivery to a channel or a task has no receiver yet (nothing creates a
        // TaskAssigned). The graph holds no posting or assigning node, only the typed outputs.
        AllActivities().Select(a => a.GetType().Name).Should().NotContain(n =>
            n.Contains("Publish", StringComparison.Ordinal) || n.Contains("Notify", StringComparison.Ordinal)
            || n.Contains("Assign", StringComparison.Ordinal) || n.Contains("Comment", StringComparison.Ordinal)
            || n.Contains("Chat", StringComparison.Ordinal));
        AllActivities().OfType<SetOutput>().Select(a => a.Id).Should().Contain(new[]
        {
            "OutputStatus", "OutputDigest", "OutputFindingCount", "OutputBlockerCount", "OutputEventCount", "OutputTruncated",
        });
    }

    [Test]
    public void Registry_DeclaresTheProducingEdge()
    {
        var edge = DocumentTypeRegistry.WorkflowInterfaces.Single(i => i.WorkflowDefinitionId == "standup-synthesis");
        edge.Produces.Should().Be(DocumentTypeKey.Findings);
        edge.Consumes.Should().BeEquivalentTo(new[] { DocumentTypeKey.Findings });
        edge.Provisional.Should().BeFalse();
    }
}
