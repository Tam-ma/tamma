using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Runtime.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Core.Acceptance;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// <c>split-parent-acceptance</c>: when every child of a split issue is closed, final
/// acceptance runs on the parent. Accepted → close; otherwise a person decides. Never a
/// re-triage or a re-split.
/// </summary>
[TestFixture]
public class SplitParentAcceptanceWorkflowTests
{
    private static Flowchart Build()
        => WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(new SplitParentAcceptanceWorkflow()));

    private static bool Leads(Flowchart f, string from, string port, string to)
        => f.Connections.Any(c => c.Source.Activity?.Id == from
                                  && (port == "" || c.Source.Port == port)
                                  && WorkflowTestHelper.ResolvedTargetId(f, c) == to);

    private static string?[] Dispatched(Flowchart f)
        => WorkflowTestHelper.GetAllActivities(f).OfType<DispatchWorkflow>()
            .Select(d => d.WorkflowDefinitionId.Expression?.Value?.ToString()).ToArray();

    [Test]
    public void RunsFinalAcceptance_AndNeverTriagesOrSplitsAgain()
    {
        var f = Build();
        Leads(f, "InitSplitParent", "", "EmitSplitParentStarted").Should().BeTrue();
        Leads(f, "EmitSplitParentStarted", "", "ParentFinalAcceptance").Should().BeTrue();
        Dispatched(f).Should().Contain(FinalAcceptanceWorkflow.DefinitionId);
        Dispatched(f).Should().NotContain(new[] { "triage-split", "triage-item-cycle", "issue-triage", "create-issues", "issue-decomposition" });
    }

    [Test]
    public void Accepted_ClosesTheParent_AndAFailedCloseIsAnError()
    {
        var f = Build();
        Leads(f, "ParentAcceptanceRoute", "Close", "CloseParent").Should().BeTrue();
        Leads(f, "CloseParent", "", "ParentClosedOk").Should().BeTrue();
        Leads(f, "ParentClosedOk", "True", "EmitSplitParentClosed").Should().BeTrue();
        Leads(f, "ParentClosedOk", "False", "SetOutcomeCloseFailed").Should().BeTrue();
        Leads(f, "SetOutcomeCloseFailed", "", "EmitSplitParentCloseFailed").Should().BeTrue();
        Leads(f, "EmitSplitParentCloseFailed", "", "MarkParentError").Should().BeTrue("a parent that did not close is marked tamma:error, not retried every tick");
    }

    [Test]
    public void Gaps_GoToAPerson_WithoutRework()
    {
        var f = Build();
        Leads(f, "ParentAcceptanceRoute", "NeedsHuman", "EmitSplitParentNeedsHuman").Should().BeTrue();
        Leads(f, "EmitSplitParentNeedsHuman", "", "SetOutcomeNeedsHuman").Should().BeTrue();
        Leads(f, "SetOutcomeNeedsHuman", "", "SplitParentOutputs").Should().BeTrue();
        Leads(f, "ParentAcceptanceRoute", "NeedsHuman", "CloseParent").Should().BeFalse();
    }

    [Test]
    public void NoResult_MarksTheParentError()
    {
        var f = Build();
        Leads(f, "ParentAcceptanceRoute", "Error", "SetOutcomeError").Should().BeTrue();
        Leads(f, "SetOutcomeError", "", "EmitSplitParentError").Should().BeTrue();
        Leads(f, "EmitSplitParentError", "", "MarkParentError").Should().BeTrue();
        Leads(f, "MarkParentError", "", "SplitParentOutputs").Should().BeTrue();
    }

    [TestCase(AcceptanceEvents.SplitParentCloseFailed, "error")]
    [TestCase(AcceptanceEvents.SplitParentError, "error")]
    [TestCase(AcceptanceEvents.SplitParentClosed, "success")]
    [TestCase(AcceptanceEvents.SplitParentNeedsHuman, "success")]
    public void Failures_AreLoudEvents(string type, string status)
        => ReviewGateEvents.StatusFor(type, null).Should().Be(status);

    [Test]
    public void TheLoop_DispatchesAReadySplitParent_ToThisWorkflow()
    {
        DispatchCycleActivity.DefinitionFor("""{"Number":7,"Type":"split-parent"}""").Should().Be(SplitParentAcceptanceWorkflow.DefinitionId);
        DispatchCycleActivity.DefinitionFor("""{"Number":7,"Type":"issue"}""").Should().Be("single-issue-cycle");
        DispatchCycleActivity.DefinitionFor("not json").Should().Be("single-issue-cycle");
        DispatchCycleActivity.DefinitionFor(null).Should().Be("single-issue-cycle");
        DispatchCycleActivity.CycleDefinitionIds.Should().Contain(SplitParentAcceptanceWorkflow.DefinitionId,
            "a running parent acceptance counts toward MaxConcurrent, so the loop does not pick the parent twice");
    }

    [Test]
    public void TheVerifier_GetsTheScopeNoteInPlaceOfADiff()
    {
        var note = SplitParentAcceptance.ScopeNote("main");
        FinalAcceptanceWorkflow.VerifyVariables("ask", "- AC-1: x", "", note)["diff"].Should().Be(note);
        FinalAcceptanceWorkflow.VerifyVariables("ask", "- AC-1: x", "", "").Should().NotContainKey("diff");
    }
}
