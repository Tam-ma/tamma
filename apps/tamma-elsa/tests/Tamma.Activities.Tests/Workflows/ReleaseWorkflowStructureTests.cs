using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Policy;
using Tamma.Activities.Tests.Workflows.DeadEnds;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

[TestFixture]
public class ReleaseWorkflowStructureTests
{
    private static FlowGraph Graph() => new(new ReleaseWorkflow());

    [Test]
    public void DefinitionId_AndGateKey()
    {
        ReleaseWorkflow.DefinitionId.Should().Be("release");
        ReleaseWorkflow.ReleaseActionKey.Should().Be("effect:git.release.create");
    }

    [Test]
    public void NothingNew_AndOpenBlockers_EndBeforeAnyModelCall()
    {
        var g = Graph();
        g.HasEdge("CollectChanges", "AnyChanges", "Done").Should().BeTrue();
        g.HasEdge("AnyChanges", "EmitNothingNew", "False").Should().BeTrue();
        g.HasEdge("AnyBlockers", "BlockOpenBlockers", "True").Should().BeTrue();
        g.Reachable("AnyChanges", "False").Should().NotContain("PlanRelease");
        g.Reachable("AnyBlockers", "True").Should().NotContain("PlanRelease");
    }

    [Test]
    public void HappyPath_Plans_WritesNotes_RunsTheAgent_OpensThePr_ThenWaitsForAPerson()
    {
        var g = Graph();
        g.HasEdge("AnyBlockers", "ComputeRuleBump", "False").Should().BeTrue();
        g.HasEdge("ComputeRuleBump", "PlanRelease").Should().BeTrue();
        g.HasEdge("PlanBlockers", "EmitPlanned", "False").Should().BeTrue();
        g.HasEdge("NotesOk", "CreateReleaseBranch", "True").Should().BeTrue();
        g.HasEdge("CreateReleaseBranch", "ChangelogRun", "Done").Should().BeTrue();
        g.HasEdge("ChangelogLanded", "OpenReleasePr", "True").Should().BeTrue();
        g.HasEdge("CiOk", "WaitForPRMerged", "True").Should().BeTrue();
        g.HasEdge("WaitForPRMerged", "CheckReleaseGate", "Merged").Should().BeTrue();
        g.HasEdge("GateAutomates", "CreateRelease", "True").Should().BeTrue();
        g.HasEdge("CreateRelease", "EmitTagged", "Created").Should().BeTrue();
        g.HasEdge("EmitDeployDispatched", "Deploy").Should().BeTrue();
        g.HasEdge("DeployOk", "SetOutcomeReleased", "True").Should().BeTrue();
    }

    [Test]
    public void Steps_NameRolesAndActions_NeverAProvider()
    {
        var g = Graph();
        var run = g.Activity<WaitForAgentRunActivity>("ChangelogRun");
        run.Role.Expression!.Value.Should().Be("tech_writer");
        run.Action.Expression!.Value.Should().Be("update-changelog");
    }

    [Test]
    public void ReleaseGate_WiresEveryOutcome_AndOnlyAutomatedPublishes()
    {
        var g = Graph();
        g.Ports("CheckReleaseGate").Should().BeEquivalentTo(CheckActionGateActivity.Edges);
        g.HasEdge("CheckReleaseGate", "GateAutomates", CheckActionGateActivity.EdgeAutomated).Should().BeTrue();
        g.HasEdge("CheckReleaseGate", "BlockGateHuman", CheckActionGateActivity.EdgeRequiresHuman).Should().BeTrue();
        g.HasEdge("CheckReleaseGate", "BlockGateDenied", CheckActionGateActivity.EdgeDenied).Should().BeTrue();
        g.HasEdge("GateAutomates", "BlockGateHuman", "False").Should().BeTrue("an unreadable gate is not a grant");
        g.Reachable("CheckReleaseGate", CheckActionGateActivity.EdgeDenied).Should().NotContain("CreateRelease");
        g.Reachable("CheckReleaseGate", CheckActionGateActivity.EdgeRequiresHuman).Should().NotContain("CreateRelease");
    }

    [Test]
    public void TheReleasePr_IsMergedByAPerson_NeverByTamma()
    {
        var g = Graph();
        // The only way to the tag is a platform merge after green CI. No step merges the PR.
        g.Sources("WaitForPRMerged").Should().Equal("CiOk");
        g.Flowchart.Activities.OfType<Elsa.Workflows.Runtime.Activities.DispatchWorkflow>()
            .Select(d => d.WorkflowDefinitionId.Expression!.Value as string)
            .Should().NotContain("merge-approval");
        g.Sources("CheckReleaseGate").Should().Equal("WaitForPRMerged");
        g.Sources("CreateRelease").Should().Equal("GateAutomates");
    }

    [Test]
    public void EveryFailure_EndsInTheFailedEvent_ThenTheOutput()
    {
        var g = Graph();
        foreach (var (source, port) in new[]
        {
            ("CollectChanges", "Error"), ("PlanOk", "False"), ("NotesOk", "False"),
            ("CreateReleaseBranch", "Error"),
            ("ChangelogRun", WaitForAgentRunActivity.OutcomeTimeout), ("ChangelogRun", WaitForAgentRunActivity.OutcomeFailed),
            ("ChangelogLanded", "False"), ("OpenReleasePr", "Error"), ("CiOk", "False"),
            ("WaitForPRMerged", "TimedOut"), ("CreateRelease", "Error"),
        })
        {
            g.Reachable(source, port).Should().Contain("EmitFailed", $"{source}/{port} must fail loudly")
                .And.Contain("OutputResult").And.NotContain("Deploy");
        }
        g.HasEdge("EmitFailed", "SetOutcomeFailed").Should().BeTrue();
    }
}
