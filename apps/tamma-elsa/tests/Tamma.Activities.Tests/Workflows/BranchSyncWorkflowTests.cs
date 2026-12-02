using Elsa.Workflows.Activities.Flowchart.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.LlmCall.Models;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

[TestFixture]
public class BranchSyncWorkflowTests
{
    private Flowchart _flowchart = null!;

    [SetUp]
    public void SetUp()
        => _flowchart = WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(new BranchSyncWorkflow()));

    private List<string> Ports(string id)
        => _flowchart.Connections.Where(c => c.Source.Activity.Id == id).Select(c => c.Source.Port ?? "").ToList();

    private string? Target(string id, string port)
        => _flowchart.Connections
            .Where(c => c.Source.Activity.Id == id && c.Source.Port == port)
            .Select(c => WorkflowTestHelper.ResolvedTargetId(_flowchart, c))
            .FirstOrDefault();

    [Test]
    public void DefinitionId_IsBranchSync()
        => WorkflowTestHelper.BuildWorkflow(new BranchSyncWorkflow()).Object.DefinitionId.Should().Be("branch-sync");

    [Test]
    public void SyncBranch_RoutesEveryOutcome()
        => Ports("SyncBranch").Should().BeEquivalentTo(new[] { "UpToDate", "Updated", "Error", "Conflict" });

    [Test]
    public void Conflict_GoesToTheResolveConflictsAgent_ThenRechecks()
    {
        _flowchart.Activities.OfType<WaitForAgentRunActivity>().Should().ContainSingle(a => a.Id == "ResolveConflicts");
        Target("ResolveRunOk", "True").Should().Be("RecheckBranch");
        Ports("RecheckBranch").Should().BeEquivalentTo(new[] { "UpToDate", "Updated", "Conflict", "Error" });
    }

    [Test]
    public void ReTest_RunsCi_AndFailedCiGoesToAHuman()
    {
        Target("ReTest", "True").Should().Be("BranchSyncCi");
        Target("ReTest", "False").Should().Be("SetBranchSyncOutputs");
        Target("BranchSyncCiOk", "True").Should().Be("SetBranchSyncOutputs");
        Target("BranchSyncCiOk", "False").Should().NotBe("SetBranchSyncOutputs");
    }

    [Test]
    public void ResolveSessionId_IsUniquePerRun()
    {
        BranchSyncWorkflow.ResolveSessionId(42, "0123-4567-89ab-cdef-ffff").Should().Be("adl-42-sync-0123456789ab");
        BranchSyncWorkflow.ResolveSessionId(42, null).Should().Be("adl-42-sync-");
    }

    [Test]
    public void IsCiAcceptable_PassedOrUnsupported()
    {
        BranchSyncWorkflow.IsCiAcceptable(new Dictionary<string, object> { ["passed"] = true }).Should().BeTrue();
        BranchSyncWorkflow.IsCiAcceptable(new Dictionary<string, object> { ["ciUnsupported"] = true }).Should().BeTrue();
        BranchSyncWorkflow.IsCiAcceptable(new Dictionary<string, object> { ["passed"] = false }).Should().BeFalse();
        BranchSyncWorkflow.IsCiAcceptable(null).Should().BeFalse();
    }

    [Test]
    public void NeedsHumanComment_NamesTheBaseAndTheReason()
    {
        var text = BranchSyncWorkflow.NeedsHumanComment("develop", "unsure: db/migrations/1.sql");
        text.Should().Contain("`develop`").And.Contain("unsure: db/migrations/1.sql");
        BranchSyncWorkflow.NeedsHumanComment(null, null).Should().Contain("`main`");
    }

    [Test]
    public void MapResponse_OnlyKnownSuccessOutcomesPass()
    {
        SyncBranchActivity.MapResponse(null).Outcome.Should().Be("Error");
        SyncBranchActivity.MapResponse(new GitCallResponse { Success = false, FailureCode = "X" }).Outcome.Should().Be("Error");
        SyncBranchActivity.MapResponse(new GitCallResponse { Success = true, Outcome = "UpToDate" }).Outcome.Should().Be("UpToDate");
        SyncBranchActivity.MapResponse(new GitCallResponse { Success = true, Outcome = "Updated" }).Outcome.Should().Be("Updated");
        SyncBranchActivity.MapResponse(new GitCallResponse { Success = true, Outcome = "Conflict" }).Outcome.Should().Be("Conflict");
        SyncBranchActivity.MapResponse(new GitCallResponse { Success = true, Outcome = "Weird" }).Outcome.Should().Be("Error");
    }

    [Test]
    public void ResolvePlanJson_CarriesBaseBranchAndPrompt()
    {
        var json = ResolveConflictsPromptActivity.BuildPlanJson("fix it", null, "main", 7);
        json.Should().Contain("\"baseBranch\":\"main\"").And.Contain("\"resolvePrompt\"").And.Contain("fix it");
    }
}
