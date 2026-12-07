using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.Tests.Workflows.DeadEnds;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

[TestFixture]
public class PrReviewFeedbackWorkflowStructureTests
{
    private static FlowGraph Graph() => new(new PrReviewFeedbackWorkflow());

    [Test]
    public void DefinitionId_IsPrReviewFeedback()
    {
        PrReviewFeedbackWorkflow.DefinitionId.Should().Be("pr-review-feedback");
        PrReviewFeedbackWorkflow.FixTask.Should().Be("review-fix");
    }

    [Test]
    public void ARound_SortsThreads_FixesThroughTheAgent_ThenRerunsTheGates()
    {
        var g = Graph();
        g.HasEdge("CollectThreads", "HasThreads", "Done").Should().BeTrue();
        g.HasEdge("RoundCapReached", "ClassifyThreads", "False").Should().BeTrue();
        g.HasEdge("AnyFixes", "FixRun", "True").Should().BeTrue();
        g.HasEdge("AnyFixes", "ReplyOnThreads", "False").Should().BeTrue();
        g.HasEdge("FixLanded", "CiGate", "True").Should().BeTrue();
        g.HasEdge("CiOk", "SecurityScan", "True").Should().BeTrue();
        g.HasEdge("ScanOk", "ReviewPanel", "True").Should().BeTrue();
        g.HasEdge("PanelOk", "SetFixed", "True").Should().BeTrue();
        g.Reachable("FixRun").Should().Contain("ReplyOnThreads", "every fix outcome still replies on the threads");
    }

    [Test]
    public void RoundCap_HandsToAPerson()
    {
        var g = Graph();
        g.HasEdge("RoundCapReached", "EmitEscalated", "True").Should().BeTrue();
        g.HasEdge("EmitEscalated", "EscalateAtCap").Should().BeTrue();
    }

    [Test]
    public void LoopBack_IsAValidElsaBackEdge()
    {
        var g = Graph();
        g.HasEdge("NeedsPerson", "CollectThreads", "False").Should().BeTrue("a clean round looks for new threads");
        g.HasEdge("NeedsPerson", "SetOutcomeNeedsHuman", "True").Should().BeTrue();

        var fc = g.Flowchart;
        var graph = new Elsa.Workflows.Activities.Flowchart.Models.FlowGraph(fc.Connections, fc.Start);
        var backEdge = fc.Connections.Single(c => c.Source.Activity.Id == "NeedsPerson" && c.Target.Activity.Id == "CollectThreads");
        graph.IsBackwardConnection(backEdge, out var valid).Should().BeTrue();
        valid.Should().BeTrue("Elsa faults on a back-edge whose target does not lie on every path to its source");
    }

    [Test]
    public void EveryPath_RemovesTheFixingLabel()
    {
        var g = Graph();
        g.Reachable("CollectThreads").Should().Contain("UnmarkFixing");
        g.HasEdge("UnmarkFixing", "OutputResult").Should().BeTrue();
    }
}
