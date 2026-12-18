using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.Tests.Workflows.DeadEnds;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 41-31 AC5 — the deployment pipeline's rollback branch has exactly ONE way in: a
/// production deploy that failed its retries in this same run. Story 41-31 gives the branch a
/// resolved rollback target; it must not add a second entry (a "rollback only" mode). Rolling
/// back a release that is already live is the separate <c>emergency-rollback</c> workflow.
///
/// <para>Written first, against the unchanged pipeline, so it was green before the amendment.</para>
/// </summary>
[TestFixture]
public class DeploymentPipelineRollbackEntryEdgeTests
{
    private static FlowGraph Graph() => new(new DeploymentPipelineWorkflow());

    [Test]
    public void RollbackBranch_HasExactlyOneInboundEdge()
    {
        Graph().Sources("EmitRollbackStarted").Should().HaveCount(1,
            "the pipeline's rollback branch has one way in; a standalone rollback is emergency-rollback");
    }

    [Test]
    public void RollbackBranch_IsReachedOnlyAfterProductionFailedItsRetries()
    {
        var g = Graph();
        g.HasEdge("ProdRetryCheck", "EmitProdFailed", "False").Should().BeTrue();
        g.Reachable("ProdRetryCheck", "False").Should().Contain("EmitRollbackStarted");

        // No other failure path reaches the rollback branch.
        foreach (var (source, port) in new[]
        {
            ("DevRetryCheck", "False"), ("StagingRetryCheck", "False"),
            ("WaitProdApproval", "Reject"), ("WaitProdApproval", "Invalid"),
            ("CheckProdDeployGate", "Denied"), ("CreateRelease", "Error"),
        })
        {
            g.Reachable(source, port).Should().NotContain("EmitRollbackStarted", $"{source}/{port} is not a failed production deploy");
        }
    }

    [Test]
    public void RollbackBranch_DispatchesTheRollbackCellOnce()
    {
        var g = Graph();
        g.Reachable("EmitRollbackStarted").Should().Contain("RollbackProd");
        g.Flowchart.Activities.Count(a => a.Id == "RollbackProd").Should().Be(1);
    }
}
