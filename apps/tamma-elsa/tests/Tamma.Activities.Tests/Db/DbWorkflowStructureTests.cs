using Elsa.Workflows.Runtime.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Db;
using Tamma.Activities.Policy;
using Tamma.Activities.Tests.Workflows.DeadEnds;
using Tamma.Core.Db;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Db;

[TestFixture]
public class DbWorkflowStructureTests
{
    private static FlowGraph Graph() => new(new DbWorkflow());

    // Convergence points get a generated "<id>Join" node; it is wiring, not a source.
    private static IEnumerable<string> Inbound(FlowGraph g, string id)
        => g.Sources(id).Where(s => s != id + "Join");

    private static string Source() => File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory,
        "..", "..", "..", "..", "..", "src", "Tamma.ElsaServer", "Workflows", "DbWorkflow.cs"));

    [Test]
    public void DefinitionId_IsDb()
        => DbWorkflow.DefinitionId.Should().Be("db");

    [Test]
    public void BadInput_StopsBeforeTheGate_AndBeforeAnyRun()
    {
        var g = Graph();
        g.HasEdge("DbKindKnown", "SetDbUnknownKind", "False").Should().BeTrue();
        g.HasEdge("DbInputsOk", "SetDbInvalid", "False").Should().BeTrue();
        foreach (var (id, port) in new[] { ("DbKindKnown", "False"), ("DbInputsOk", "False") })
            g.Reachable(id, port).Should().NotContain(new[] { "CheckDbGate", "DbRead", "DbDryRun", "DbWrite", "DbApply", "DbWriteMigration" });
    }

    [Test]
    public void OnlyLocal_SkipsTheGate()
    {
        var g = Graph();
        g.HasEdge("DbIsLocal", "SetDbLocalRoute", "True").Should().BeTrue();
        g.HasEdge("DbIsLocal", "CheckDbGate", "False").Should().BeTrue();
        DbWorkflow.InputsValid("acme/app", 1, DbKinds.Read, "local", "count rows", "TAMMA_DB_LOCAL").Should().BeNull();
    }

    [TestCase("", 1, "read", "q", "TAMMA_DB_PROD")]
    [TestCase("acme/app", 0, "read", "q", "TAMMA_DB_PROD")]
    [TestCase("acme/app", 1, "read", " ", "TAMMA_DB_PROD")]
    [TestCase("acme/app", 1, "read", "q", "DATABASE_URL")]
    [TestCase("acme/app", 1, "read", "q", null)]
    [TestCase("acme/app", 1, "update", "q", "TAMMA_DB_DEV")]
    public void InputsValid_RefusesMissingInputs_AndACredentialOfAnotherEnvironment(
        string repo, int issue, string kind, string request, string? credential)
        => DbWorkflow.InputsValid(repo, issue, kind, "prod", request, credential).Should().NotBeNull();

    [Test]
    public void ALocalTask_CannotCarryTheProdCredential()
        => DbWorkflow.InputsValid("acme/app", 1, DbKinds.Update, "local", "fix", "TAMMA_DB_PROD").Should().NotBeNull();

    [Test]
    public void TheGate_WiresEveryOutcome_AndDeniedRunsNothing()
    {
        var g = Graph();
        g.Ports("CheckDbGate").Should().BeEquivalentTo(CheckActionGateActivity.Edges);
        g.HasEdge("CheckDbGate", "SetDbDenied", CheckActionGateActivity.EdgeDenied).Should().BeTrue();
        g.HasEdge("CheckDbGate", "SetDbGateRoute", CheckActionGateActivity.EdgeAutomated).Should().BeTrue();
        g.HasEdge("CheckDbGate", "SetDbGateRoute", CheckActionGateActivity.EdgeRequiresHuman).Should().BeTrue();
        g.Reachable("CheckDbGate", CheckActionGateActivity.EdgeDenied)
            .Should().Contain("EmitDbAccessDenied").And.NotContain(new[] { "DbRead", "DbDryRun", "DbWrite", "DbApply" });
    }

    [Test]
    public void AWrite_DryRunsFirst_ChecksTheBackup_ThenAsksOrRuns()
    {
        var g = Graph();
        g.HasEdge("DbIsWrite", "DbDryRun", "True").Should().BeTrue();
        g.HasEdge("DbDryRunValid", "EmitDbDryRun", "True").Should().BeTrue();
        g.HasEdge("EmitDbDryRun", "DbWriteBackupOk").Should().BeTrue();
        g.HasEdge("DbWriteBackupOk", "DbFileBackupFinding", "False").Should().BeTrue();
        g.HasEdge("DbWriteBackupOk", "DbWriteNeedsHuman", "True").Should().BeTrue();
        g.HasEdge("DbWriteNeedsHuman", "SetDbApproveWrite", "True").Should().BeTrue();
        g.HasEdge("DbWriteNeedsHuman", "DbWrite", "False").Should().BeTrue();
        Inbound(g, "DbWrite").Should().BeEquivalentTo("DbWriteNeedsHuman", "DbWriteStillBacked");
    }

    [Test]
    public void NoBackup_FilesAFinding_AndChangesNothing()
    {
        var g = Graph();
        g.Activity<DispatchWorkflow>("DbFileBackupFinding").WorkflowDefinitionId.Expression!.Value.Should().Be("create-issues");
        g.Reachable("DbFileBackupFinding").Should().Contain("EmitDbBackupMissing").And.Contain("SetDbNoBackup")
            .And.NotContain(new[] { "DbWrite", "DbApply" });
        Inbound(g, "DbFileBackupFinding").Should().BeEquivalentTo("DbWriteBackupOk", "DbApplyBackupOk", "DbWriteStillBacked", "DbApplyStillBacked");
    }

    [Test]
    public void TheApproval_WiresEveryDecision_AndOnlyApproveRuns()
    {
        var g = Graph();
        g.Ports("DbWaitApproval").Should().BeEquivalentTo(
            WaitForDbApprovalActivity.OutcomeApprove, WaitForDbApprovalActivity.OutcomeReject, WaitForDbApprovalActivity.OutcomeInvalid);
        g.Reachable("DbWaitApproval", WaitForDbApprovalActivity.OutcomeReject).Should().NotContain(new[] { "DbRead", "DbWrite", "DbApply" });
        g.Reachable("DbWaitApproval", WaitForDbApprovalActivity.OutcomeInvalid).Should().NotContain(new[] { "DbRead", "DbWrite", "DbApply" });
        g.HasEdge("DbApprovedRead", "DbRead", "True").Should().BeTrue();
        // The wait has no time limit: the backup is checked again before the change runs.
        g.HasEdge("DbApprovedWrite", "DbWriteStillBacked", "True").Should().BeTrue();
        g.HasEdge("DbWriteStillBacked", "DbWrite", "True").Should().BeTrue();
        g.HasEdge("DbWriteStillBacked", "DbFileBackupFinding", "False").Should().BeTrue();
        g.HasEdge("DbApprovedWrite", "DbApplyStillBacked", "False").Should().BeTrue();
        g.HasEdge("DbApplyStillBacked", "DbApply", "True").Should().BeTrue();
        g.HasEdge("DbApplyStillBacked", "DbFileBackupFinding", "False").Should().BeTrue();
        Inbound(g, "DbAskApproval").Should().BeEquivalentTo("SetDbApproveRead", "SetDbApproveWrite", "SetDbApproveApply");
    }

    [Test]
    public void AWriteThatTimesOut_NeedsAPerson_AndAMismatchFails()
    {
        var g = Graph();
        g.HasEdge("DbWrite", "SetDbWriteUnknown", WaitForAgentRunActivity.OutcomeTimeout).Should().BeTrue();
        g.HasEdge("DbWrite", "SetDbWriteFailed", WaitForAgentRunActivity.OutcomeFailed).Should().BeTrue();
        g.HasEdge("DbWriteChecked", "SetDbWriteFailed", "False").Should().BeTrue();
    }

    [Test]
    public void AMigration_IsWritten_RoundTripped_Reviewed_Merged_ThenApplied()
    {
        var g = Graph();
        g.HasEdge("DbIsApply", "DbBranch", "False").Should().BeTrue();
        g.HasEdge("DbBranchOk", "DbWriteMigration", "True").Should().BeTrue();
        g.HasEdge("DbRoundTripOk", "EmitDbMigrationTested", "True").Should().BeTrue();
        g.HasEdge("EmitDbMigrationTested", "DbReviewMigration").Should().BeTrue();
        g.HasEdge("DbReviewApproved", "EmitDbMigrationReviewed", "True").Should().BeTrue();
        g.HasEdge("DbCiOk", "DbMergeApproval", "True").Should().BeTrue();
        g.HasEdge("DbMerged", "DbPreflight", "True").Should().BeTrue();
        g.HasEdge("DbIsApply", "DbPreflight", "True").Should().BeTrue();
        g.HasEdge("DbAnyPending", "DbApplyBackupOk", "True").Should().BeTrue();
        g.HasEdge("DbApplyBackupOk", "DbFileBackupFinding", "False").Should().BeTrue();
        g.Activity<DispatchWorkflow>("DbMergeApproval").WorkflowDefinitionId.Expression!.Value.Should().Be("merge-approval");
    }

    [Test]
    public void MigrationRetries_AreBounded()
    {
        var g = Graph();
        g.HasEdge("DbRoundTripOk", "DbRetryAfterTest", "False").Should().BeTrue();
        g.HasEdge("DbRetryAfterTest", "SetDbTestExhausted", "False").Should().BeTrue();
        g.HasEdge("DbReviewApproved", "DbRetryAfterReview", "False").Should().BeTrue();
        g.HasEdge("DbRetryAfterReview", "SetDbReviewExhausted", "False").Should().BeTrue();
        DbWork.MaxMigrationRetries.Should().Be(2);
    }

    [Test]
    public void Runs_NameRolesAndActions_NeverAProvider()
    {
        var g = Graph();
        foreach (var (id, task) in new[]
        {
            ("DbRead", DbWork.ReadTask), ("DbDryRun", DbWork.DryRunTask), ("DbWrite", DbWork.WriteTask),
            ("DbPreflight", DbWork.DryRunTask), ("DbApply", DbWork.ApplyTask),
        })
        {
            var run = g.Activity<WaitForAgentRunActivity>(id);
            run.Role.Expression!.Value.Should().Be("developer");
            run.Action.Expression!.Value.Should().Be("query-data");
            run.Task.Expression!.Value.Should().Be(task);
        }
        var write = g.Activity<WaitForAgentRunActivity>("DbWriteMigration");
        write.Role.Expression!.Value.Should().Be("developer");
        write.Action.Expression!.Value.Should().Be("write-migration");
        var review = g.Activity<WaitForAgentRunActivity>("DbReviewMigration");
        review.Role.Expression!.Value.Should().Be("senior_developer");
        review.Action.Expression!.Value.Should().Be("review-migration");

        Source().Should().NotContain("AgentProvider").And.NotContain("claude-code");
    }

    [Test]
    public void EveryRun_RoutesEveryOutcome()
    {
        var g = Graph();
        foreach (var id in new[] { "DbRead", "DbDryRun", "DbWrite", "DbPreflight", "DbApply", "DbWriteMigration", "DbReviewMigration" })
            g.Ports(id).Should().BeEquivalentTo(
                new[] { WaitForAgentRunActivity.OutcomeReceived, WaitForAgentRunActivity.OutcomeTimeout, WaitForAgentRunActivity.OutcomeFailed }, id);
    }

    [Test]
    public void EveryPath_EndsInTheCompletedEvent_ThenTheOutputs()
    {
        var g = Graph();
        g.HasEdge("EmitDbCompleted", "SetDbOutputs").Should().BeTrue();
        foreach (var (source, port) in new[]
        {
            ("DbKindKnown", "False"), ("CheckDbGate", CheckActionGateActivity.EdgeDenied),
            ("DbRead", WaitForAgentRunActivity.OutcomeFailed), ("DbDryRunValid", "False"),
            ("DbWriteBackupOk", "False"), ("DbWaitApproval", WaitForDbApprovalActivity.OutcomeReject),
            ("DbBranchOk", "False"), ("DbCiOk", "False"), ("DbMerged", "False"),
            ("DbAnyPending", "False"), ("DbApplied", "False"),
        })
            g.Reachable(source, port).Should().Contain("EmitDbCompleted", $"{source}/{port}").And.Contain("SetDbOutputs");
    }

    [Test]
    public void NoSecretValue_IsEverPutInAnEvent()
    {
        // Events carry the credential's NAME at most; the flow never reads a secret value.
        var source = Source();
        source.Should().NotContain("TAMMA_DB_CREDENTIAL");
        source.Should().NotContain("ISecretStore");
    }
}
