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
using Tamma.Activities.Review;
using Tamma.Api.Services.Agents;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 41-17A — structure pins for <see cref="DiffReviewWorkflow"/>, a thin binding over
/// <c>document-lifecycle</c> that reviews a diff the caller supplies and produces a typed
/// <c>review</c> document from the <c>(senior_developer, review-diff)</c> cell. Clause for clause the
/// epic-41 rule 1 (a)–(f) set, plus the cell split: the incumbent <c>code-review</c> workflow keeps
/// its own cell and runner-verdict template.
/// </summary>
[TestFixture]
public class DiffReviewWorkflowStructureTests
{
    private const string Workflow = "DiffReviewWorkflow";

    private static Flowchart Flowchart()
        => WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(new DiffReviewWorkflow()));

    private static System.Collections.Generic.List<IActivity> AllActivities() => StructureWalk.All(Flowchart());

    private static System.Collections.Generic.IDictionary<string, object> DispatchInput()
    {
        var input = TaxonomyDriftBuildTests.MaterializeDispatchInput(Workflow, "DispatchLifecycle");
        input.Should().NotBeNull();
        return input!;
    }

    [Test]
    public void Workflow_BuildsWithoutError()
        => ((Action)(() => WorkflowTestHelper.BuildWorkflow(new DiffReviewWorkflow()))).Should().NotThrow();

    [Test]
    public void Workflow_HasTheDeclaredDefinitionId_NotTheIncumbents()
    {
        WorkflowTestHelper.BuildWorkflow(new DiffReviewWorkflow()).Object.DefinitionId
            .Should().Be(DiffReviewWorkflow.DefinitionId).And.Be("diff-review");
        WorkflowTestHelper.BuildWorkflow(new CodeReviewWorkflow()).Object.DefinitionId
            .Should().Be("code-review", "the incumbent keeps its id and both its callers");
    }

    [Test]
    public void Workflow_ThreadsTenantId()
        => WorkflowTestHelper.BuildWorkflow(new DiffReviewWorkflow()).Object.Variables
            .Any(v => v.Name == "TenantId").Should().BeTrue();

    [Test]
    public void Workflow_HasNoRetryPlumbingVariables()
    {
        var names = WorkflowTestHelper.BuildWorkflow(new DiffReviewWorkflow())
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
    public void DispatchLifecycle_HandsTheDiffReviewPair_TheReviewType_AndADeclaredCarrier()
    {
        TaxonomyDriftBuildTests.ScanLifecycleBindingDispatches().Should().Contain(p =>
            p.Workflow == Workflow && p.DispatchId == "DispatchLifecycle" &&
            p.Role == AgentRole.SeniorDeveloper.ToWire() && p.Action == AgentAction.ReviewDiff.ToWire());

        var input = DispatchInput();
        (input["documentType"] as string).Should().Be("review");
        (input["feedbackVariableName"] as string).Should().Be("repairNotes",
            "repair and revise notes must land in a carrier review-diff.md declares");
    }

    [Test]
    public void DispatchLifecycle_NamesNoReviewer_TheRulesDo()
    {
        // AC5 — the reviewer comes from the acceptance rules the lifecycle reads. The binding forwards
        // the caller's rules and names no reviewer role or reviewer action of its own.
        var input = DispatchInput();
        input.Should().ContainKey("acceptanceRulesJson");
        input.Keys.Should().NotContain(k => k.StartsWith("reviewer", StringComparison.OrdinalIgnoreCase));
        input.Values.OfType<string>().Should().NotContain(v =>
            v == AgentAction.PlanReview.ToWire() || v == AgentAction.CodeReview.ToWire());
    }

    [Test]
    public void DispatchLifecycle_HandsTheParent_TheSession_AndABoundedWait()
    {
        var input = DispatchInput();
        input.Should().ContainKey("parentDocumentId");
        input.Should().ContainKey("sessionId");
        input["decisionExpiryMinutes"].Should().Be(LifecycleBindingHelper.DefaultDecisionExpiryMinutes,
            "a person signs off the review at 70–84 autonomy; the wait must end");
        AllActivities().OfType<SetOutput>().Select(a => a.Id)
            .Should().Contain(new[] { "OutputSessionId", "OutputParentDocumentId", "OutputReview", "OutputDecision" });
    }

    [Test]
    public void Workflow_CarriesTheReEntryAndTheContextFetches()
    {
        AllActivities().OfType<ComputeReEntryPositionActivity>().Should().ContainSingle();
        AllActivities().OfType<FetchLatestAcceptedDocumentActivity>().Select(a => a.Id)
            .Should().BeEquivalentTo(new[] { "FetchConsumedAcceptanceCriteria", "FetchConsumedPlan" });
    }

    [Test]
    public void Workflow_DeclaresLatestStateReEntry()
    {
        // AC7 — a thin binding owns no bookmark; the accept gate suspends in the lifecycle child.
        var decl = typeof(DiffReviewWorkflow).GetCustomAttribute<ResumeBehaviorAttribute>(inherit: false);
        decl.Should().NotBeNull();
        decl!.Mode.Should().Be(ResumeMode.LatestStateReEntry);
    }

    [Test]
    public void Workflow_HasNoBookmarkSuspendActivity()
        => AllActivities().Where(a => a.GetType().Name.StartsWith("Wait", StringComparison.Ordinal))
            .Should().BeEmpty("the accept-gate suspend is inside the dispatched document-lifecycle child");

    [Test]
    public void Workflow_RoutesOnlyTypedValues()
        => AllActivities().OfType<FlowDecision>().Select(d => d.Id)
            .Should().BeEquivalentTo(new[] { "AlreadyAccepted", "ConsumedReadable", "FreshRun", "HasIssue", "InputsValid", "LifecycleAccepted", "ReEntryReadOk", "StartedThisRun" });

    [Test]
    public void Workflow_EmitsTheDiffReviewFamily_WithALoudFailure()
    {
        AllActivities().OfType<EmitDomainLifecycleEventActivity>().Select(a => a.Id)
            .Should().BeEquivalentTo(new[] { "EmitDiffReviewStarted", "EmitDiffReviewVerdict", "EmitDiffReviewReused", "EmitDiffReviewFailed" });

        DiffReviewEvents.Started.Should().Be("DIFF_REVIEW.RUN.STARTED");
        DiffReviewEvents.Verdict.Should().Be("DIFF_REVIEW.RUN.VERDICT");
        DiffReviewEvents.Reused.Should().Be("DIFF_REVIEW.RUN.REUSED");
        DiffReviewEvents.Failed.Should().Be("DIFF_REVIEW.RUN.FAILED");
        EmitDomainLifecycleEventActivity.StatusForEvent(DiffReviewEvents.Failed).Should().Be("error");
        EmitDomainLifecycleEventActivity.StatusForEvent(DiffReviewEvents.Started).Should().Be("started");
        EmitDomainLifecycleEventActivity.StatusForEvent(DiffReviewEvents.Verdict).Should().Be("success");
        EmitDomainLifecycleEventActivity.StatusForEvent(DiffReviewEvents.Reused).Should().Be("success");
        typeof(CodeReviewEvents).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(f => f.GetValue(null) as string)
            .Should().NotContain(e => e != null && e.StartsWith("DIFF_REVIEW.", StringComparison.Ordinal),
                "CODE_REVIEW.* stays the incumbent's family; one family per aggregate");
    }

    [Test]
    public void AnIncompleteRun_GoesStraightToTheLoudFailure()
    {
        var connections = Flowchart().Connections;
        connections.Should().Contain(c => c.Source.Activity.Id == "ReadInputs" && c.Target.Activity.Id == "InputsValid");
        connections.Should().Contain(c => c.Source.Activity.Id == "InputsValid" && c.Source.Port == "False"
                                          && c.Target.Activity.Id == "EmitDiffReviewFailed");
    }

    [Test]
    public void EveryPathThatDispatches_ReadsTheContext_WhenThereIsAnIssue()
    {
        // A re-entry must see the same context as the first draft, so both FreshRun exits reach the
        // issue check; only STARTED is fresh-run only. No issue means no context, not a failure.
        var connections = Flowchart().Connections;
        connections.Should().Contain(c => c.Source.Activity.Id == "FreshRun" && c.Source.Port == "False"
                                          && c.Target.Activity.Id == "HasIssue");
        connections.Should().Contain(c => c.Source.Activity.Id == "EmitDiffReviewStarted"
                                          && c.Target.Activity.Id == "HasIssue");
        connections.Should().Contain(c => c.Source.Activity.Id == "HasIssue" && c.Source.Port == "True"
                                          && c.Target.Activity.Id == "FetchConsumedAcceptanceCriteria");
        connections.Should().Contain(c => c.Source.Activity.Id == "HasIssue" && c.Source.Port == "False"
                                          && c.Target.Activity.Id == "DispatchLifecycle");
    }

    // ── the cell ─────────────────────────────────────────────────────

    [Test]
    public void TheCell_RepliesWithTheReviewWire_AndDeclaresEveryVariableTheBindingSends()
    {
        var template = Tamma.Api.Auth.SystemPrompts.GetRoleAction(
            AgentRole.SeniorDeveloper.ToWire(), AgentAction.ReviewDiff.ToWire());

        template.Should().NotBeNull();
        template!.EnableTools.Should().BeFalse("the binding hands the model the diff; it reads nothing else");
        template.Template.Should().Contain("\"subject\"").And.Contain("\"decision\"").And.Contain("\"suggestedFix\"")
            .And.Contain("\"kind\": \"diff\"");

        var sent = System.Text.Json.JsonSerializer.Deserialize<System.Collections.Generic.Dictionary<string, object>>(
            (string)DispatchInput()["producerVariablesJson"])!;
        template.Variables.Should().Contain(sent.Keys,
            "a supplied but undeclared variable is dropped at render, and the model never sees it");
        template.Variables.Should().Contain("repairNotes");
    }

    [Test]
    public void TheCell_IsTheSeniorDevelopers_AndTheIncumbentKeepsCodeReview()
    {
        Tamma.Api.Services.Agents.RolePhaseMap.EligibleActions[AgentRole.SeniorDeveloper].Should().Contain(AgentAction.ReviewDiff);

        // The incumbent's AnalyzeChanges and the code-review panel still read the runner verdict
        // wire from (senior_developer, code-review); the new Review-wire cell is separate.
        TaxonomyDriftBuildTests.EnumerateAllDispatchPairs().Should().Contain(p =>
            p.Workflow == "CodeReviewWorkflow" && p.Role == "senior_developer" && p.Action == "code-review");
        TaxonomyDriftBuildTests.EnumerateAllDispatchPairs().Should().NotContain(p =>
            p.Workflow == "CodeReviewWorkflow" && p.Action == AgentAction.ReviewDiff.ToWire());
        Tamma.Api.Auth.SystemPrompts.GetRoleAction("senior_developer", "code-review")!.Template
            .Should().Contain("\"issuesBySeverity\"", "the runner verdict wire is unchanged");
    }

    [TestCase("AnalyzeChanges", "code-review", new[] { "prDescription", "reviewCommentsJson", "diff" })]
    [TestCase("GenerateGuidance", "mentor-feedback", new[] { "analysis", "skillLevel" })]
    public void AC6b_TheIncumbentsDispatches_SupplyExactlyTheseKeys_AllDeclared(string dispatchId, string action, string[] keys)
    {
        // AC6b: every variable CodeReviewWorkflow hands its two llm-call dispatches is declared by the
        // target template, or it is dropped at render. Pinned as the exact key set, so a key added to
        // the dispatch without the template has to change this test too.
        var input = TaxonomyDriftBuildTests.MaterializeDispatchInput("CodeReviewWorkflow", dispatchId);
        input.Should().NotBeNull();
        var supplied = ((System.Collections.Generic.IDictionary<string, object>)input!["variables"]).Keys;
        supplied.Should().BeEquivalentTo(keys);

        var template = Tamma.Api.Auth.SystemPrompts.GetRoleAction("senior_developer", action);
        template.Should().NotBeNull();
        template!.Variables.Should().Contain(supplied, $"(senior_developer, {action}) must declare every key it is sent");
    }

    [Test]
    public void Registry_TheDiffReviewEdge_ReplacesTheProvisionalCodeReviewRow()
    {
        var edge = DocumentTypeRegistry.WorkflowInterfaces.Single(i => i.WorkflowDefinitionId == "diff-review");
        edge.Produces.Should().Be(DocumentTypeKey.Review);
        edge.Consumes.Should().BeEquivalentTo(new[] { DocumentTypeKey.AcceptanceCriteria, DocumentTypeKey.Plan });
        edge.Provisional.Should().BeFalse();

        DocumentTypeRegistry.WorkflowInterfaces.Should().NotContain(i => i.WorkflowDefinitionId == "code-review",
            "code-review produces no document; its provisional row was a seed guess");
    }
}
