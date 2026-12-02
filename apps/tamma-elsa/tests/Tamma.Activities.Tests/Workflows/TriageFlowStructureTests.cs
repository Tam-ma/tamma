using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Runtime.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>Structure pins for triage-ambiguity, triage-split and desktop-triage.</summary>
[TestFixture]
public class TriageFlowStructureTests
{
    private static Flowchart Chart(Elsa.Workflows.WorkflowBase w)
        => WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(w));

    private static bool HasEdge(Flowchart f, string from, string? port, string to)
        => f.Connections.Any(c => c.Source.Activity.Id == from && (port == null || c.Source.Port == port)
            && (c.Target.Activity.Id == to || c.Target.Activity.Id == to + "Join"));

    private static string? Target(Flowchart f, string id)
    {
        var d = f.Activities.OfType<DispatchWorkflow>().Single(x => x.Id == id);
        return d.WorkflowDefinitionId?.Expression?.Value?.ToString();
    }

    [Test]
    public void Ambiguity_scores_then_asks_only_when_unclear()
    {
        var f = Chart(new TriageAmbiguityWorkflow());
        Target(f, "ScoreAmbiguity").Should().Be("ambiguity-scoring");
        Target(f, "AskClarifyingQuestions").Should().Be("clarifying-questions");
        HasEdge(f, "AskNeeded", "Ask", "AskClarifyingQuestions").Should().BeTrue();
        HasEdge(f, "AskNeeded", "Done", "SetOutputs").Should().BeTrue();
        HasEdge(f, "NoteNeeded", "True", "NoteAssumption").Should().BeTrue();
    }

    [Test]
    public void Split_decomposes_without_a_second_context_scan_and_scans_each_child()
    {
        var f = Chart(new TriageSplitWorkflow());
        Target(f, "Decompose").Should().Be("issue-decomposition");
        Target(f, "CreateChildren").Should().Be("create-issues");
        HasEdge(f, "WorthSplitting", "True", "CreateChildren").Should().BeTrue();
        HasEdge(f, "WorthSplitting", "False", "NotSplit").Should().BeTrue();
        HasEdge(f, "ReadChildren", null, "ScanChildren").Should().BeTrue();
    }

    [Test]
    public void Desktop_triage_has_the_step_and_wait_loop()
    {
        var f = Chart(new DesktopTriageWorkflow());
        HasEdge(f, "PrepareStep", "ExecuteStep", "WaitForDesktopStep").Should().BeTrue();
        HasEdge(f, "PrepareStep", "AwaitHuman", "WaitForHumanResponse").Should().BeTrue();
        HasEdge(f, "PrepareStep", "Terminal", "FinishTriage").Should().BeTrue();
        HasEdge(f, "AdvanceTriage", null, "PrepareStep").Should().BeTrue();
        HasEdge(f, "ApplyHumanResponse", null, "PrepareStep").Should().BeTrue();
        Tamma.ElsaServer.BrainCell.ElsaBrainCellBridgeService.RootWorkflows
            .Should().ContainKey("desktop-triage");
    }
}
