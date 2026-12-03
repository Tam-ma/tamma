using System.Reflection;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Runtime.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Hosting;
using Tamma.Activities.Policy;
using Tamma.Core.Documents.Resume;
using Tamma.Core.Hosting;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>Structure of the <c>hosting</c> workflow.</summary>
[TestFixture]
public class HostingWorkflowTests
{
    private Flowchart _f = null!;

    [SetUp]
    public void SetUp() => _f = WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(new HostingWorkflow()));

    private string? Target(string id, string? port = null)
        => _f.Connections
            .Where(c => c.Source.Activity.Id == id && (port is null || c.Source.Port == port))
            .Select(c => WorkflowTestHelper.ResolvedTargetId(_f, c))
            .FirstOrDefault();

    private HashSet<string> Reachable(string id, string? port = null)
    {
        var seen = new HashSet<string>();
        var queue = new Queue<string>();
        foreach (var c in _f.Connections.Where(c => c.Source.Activity.Id == id && (port is null || c.Source.Port == port)))
            if (c.Target.Activity.Id is { } t && seen.Add(t)) queue.Enqueue(t);
        while (queue.Count > 0)
        {
            var next = queue.Dequeue();
            foreach (var c in _f.Connections.Where(c => c.Source.Activity.Id == next))
                if (c.Target.Activity.Id is { } t && seen.Add(t)) queue.Enqueue(t);
        }
        return seen;
    }

    private static string Source()
        => File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory,
            "..", "..", "..", "..", "..", "src", "Tamma.ElsaServer", "Workflows", "HostingWorkflow.cs"));

    [Test]
    public void DefinitionId_AndSuspendPoint()
    {
        WorkflowTestHelper.BuildWorkflow(new HostingWorkflow()).Object.DefinitionId.Should().Be("hosting");
        typeof(HostingWorkflow).GetCustomAttribute<ResumeBehaviorAttribute>()!.SuspendActivities
            .Should().Equal(typeof(WaitForAgentRunActivity));
    }

    [Test]
    public void Gate_IsHostingChange_AndOnlyADenialStopsIt()
    {
        var gate = _f.Activities.OfType<CheckActionGateActivity>().Single();
        gate.ActionKey.Expression!.Value.Should().Be("effect:hosting.change");
        Target("CheckHostingGate", CheckActionGateActivity.EdgeDenied).Should().Be("SetHostingRefused");
        Target("CheckHostingGate", CheckActionGateActivity.EdgeAutomated).Should().Be("HostingGateRead");
        Target("CheckHostingGate", CheckActionGateActivity.EdgeRequiresHuman).Should().Be("HostingGateRead");
        Target("HostingGateRead", "True").Should().Be("HostingIsSetup");
        Target("HostingGateRead", "False").Should().Be("SetHostingGateUnavailable");
        Reachable("SetHostingGateUnavailable").Should().NotContain(new[] { "PlanHosting", "HostingDeploy", "CheckHostingSecrets" });
        Source().Should().Contain("gateOutcome.Get(ctx) != CheckActionGateActivity.OutcomeUnavailable", "an unreadable gate fails closed");
        Reachable("SetHostingRefused").Should().NotContain(new[] { "PlanHosting", "HostingDeploy", "CheckHostingSecrets" });
    }

    [Test]
    public void Setup_Plans_Writes_OpensAPr_AndWaitsForAPersonToMerge()
    {
        Target("HostingIsSetup", "True").Should().Be("PlanHosting");
        Target("HostingPlanOk", "True").Should().Be("CreateHostingBranch");
        Target("CreateHostingBranch", "Done").Should().Be("WriteHosting");
        Target("HostingWriteLanded", "True").Should().Be("OpenHostingPr");
        Target("HostingCiOk", "True").Should().Be("WaitHostingPrMerged");
        Target("WaitHostingPrMerged", "Merged").Should().Be("EmitHostingAccepted");
        Target("EmitHostingAccepted").Should().Be("CheckHostingSecrets");
        Target("WaitHostingPrMerged", "TimedOut").Should().Be("SetHostingNotMerged");
        Reachable("SetHostingNotMerged").Should().NotContain("HostingDeploy");
        Source().Should().NotContain("new MergeWorkflow").And.NotContain("\"merge\"", "Tamma never merges the hosting PR");
    }

    [Test]
    public void BadInput_StopsBeforeTheGate()
    {
        Target("HostingInputsOk", "False").Should().Be("SetHostingBadInput");
        Target("HostingInputsOk", "True").Should().Be("ReadHostingRepoConfig");
        Reachable("SetHostingBadInput").Should().NotContain("CheckHostingGate");
    }

    [Test]
    public void Apply_SkipsThePlan_AndStartsAtTheSecretCheck()
    {
        Target("HostingIsSetup", "False").Should().Be("CheckHostingSecrets");
    }

    [Test]
    public void Runs_AreDevopsRuns_ReadOnlyExceptTheWrite()
    {
        var runs = _f.Activities.OfType<WaitForAgentRunActivity>().ToDictionary(r => r.Id);
        runs["PlanHosting"].Task.Expression!.Value.Should().Be(HostingFlows.ReadTask);
        runs["WriteHosting"].Task.Expression!.Value.Should().Be(HostingFlows.WriteTask);
        runs["CheckHostingSecrets"].Task.Expression!.Value.Should().Be(HostingFlows.ReadTask);
        runs["VerifyHosting"].Task.Expression!.Value.Should().Be(HostingFlows.ReadTask);
        foreach (var r in runs.Values) r.Role.Expression!.Value.Should().Be("devops");
        runs["PlanHosting"].Action.Expression!.Value.Should().Be("plan-deployment");
        runs["WriteHosting"].Action.Expression!.Value.Should().Be("implement-infrastructure");
        runs["CheckHostingSecrets"].Action.Expression!.Value.Should().Be("monitor-health");
        runs["VerifyHosting"].Action.Expression!.Value.Should().Be("monitor-health");
        Source().Should().NotContain("AgentProvider", "steps name roles, never providers");
    }

    [Test]
    public void MissingSecrets_FileAnIssue_AndNeverDeploy()
    {
        Target("HostingSecretsSwitch", "Missing").Should().Be("SetHostingSecretsMissing");
        Target("HostingSecretsSwitch", "Failed").Should().Be("SetHostingSecretsFailed");
        Target("HostingSecretsSwitch", "Ok").Should().Be("EmitHostingSecretsChecked");
        var after = Reachable("SetHostingSecretsMissing");
        after.Should().Contain("FileHostingIssues");
        after.Should().NotContain("HostingDeploy");
    }

    [Test]
    public void Deploy_IsThePipeline_WithAPersonAtEveryStage()
    {
        Target("HostingPipelineCovers", "True").Should().Be("HostingDeploy");
        Target("HostingPipelineCovers", "False").Should().Be("SetHostingNotCovered");
        var deploy = _f.Activities.OfType<DispatchWorkflow>().Single(d => d.Id == "HostingDeploy");
        deploy.WorkflowDefinitionId.Expression!.Value.Should().Be("deployment-pipeline");
        var src = Source();
        src.Should().Contain("[\"requireProdApproval\"] = HostingAccess.NeedsPerson(DebugEnvironment.Prod)");
        src.Should().Contain("[\"requireStagingApproval\"] = HostingAccess.NeedsPerson(DebugEnvironment.Staging)");
        src.Should().Contain("[\"requireDevApproval\"] = HostingAccess.NeedsPerson(DebugEnvironment.Dev)");
        src.Should().Contain("[\"skipRelease\"] = true");
        src.Should().Contain("HostingFlows.IsCommitSha(runCommit.Get(ctx))", "the deployed commit is the one the secret check's runner checked out");
        Target("HostingDeployOk", "True").Should().Be("EmitHostingProvisioned");
        Target("EmitHostingProvisioned").Should().Be("VerifyHosting");
    }

    [Test]
    public void Verify_RoutesDomainFailuresToAPerson()
    {
        Target("HostingVerifySwitch", "Ok").Should().Be("SetHostingCompleted");
        Target("HostingVerifySwitch", "Domain").Should().Be("SetHostingDomainFailed");
        Target("HostingVerifySwitch", "Failed").Should().Be("SetHostingVerifyFailed");
        Reachable("SetHostingDomainFailed").Should().Contain("FileHostingIssues");
    }

    [Test]
    public void EveryRoute_EndsInOneTerminalEvent_ThenOutputs()
    {
        foreach (var start in new[]
                 {
                     "SetHostingBadInput", "SetHostingRefused", "SetHostingGateUnavailable", "SetHostingPlanFailed", "SetHostingBranchFailed",
                     "SetHostingWriteFailed", "SetHostingPrFailed", "SetHostingCiFailed", "SetHostingNotMerged",
                     "SetHostingSecretsMissing", "SetHostingSecretsFailed", "SetHostingNotCovered", "SetHostingDeployFailed",
                     "SetHostingDomainFailed", "SetHostingVerifyFailed", "SetHostingCompleted",
                 })
        {
            var after = Reachable(start);
            after.Should().Contain("HostingSucceeded", start);
            after.Should().Contain("SetHostingOutputs", start);
            after.Should().Contain("FinishHosting", start);
        }
        Target("HostingSucceeded", "True").Should().Be("EmitHostingCompleted");
        Target("HostingSucceeded", "False").Should().Be("EmitHostingStopped");
    }

    [Test]
    public void Events_CarryNoSecretNames()
    {
        // Event data is built from environment names, counts, numbers and reasons only.
        foreach (var e in _f.Activities.OfType<EmitHostingEventActivity>())
            e.Id.Should().StartWith("EmitHosting");
        Source().Should().NotContain("[\"secrets\"]", "no event or output carries secret names");
    }

    [Test]
    public void BranchName_IsATammaBranch()
    {
        HostingWorkflow.BranchName("0123456789abcdefXYZ").Should().Be("tamma/hosting-0123456789ab");
        HostingWorkflow.BranchName("").Should().Be("tamma/hosting-run");
    }

    [Test]
    public void DetailFor_CoversEveryReason()
    {
        foreach (var f in typeof(HostingWorkflow.Reason).GetFields())
        {
            var code = (string)f.GetValue(null)!;
            HostingWorkflow.DetailFor(code).Should().NotBe(code, code);
        }
    }

    [Test]
    public void EventActivity_TagsAndFailureStatus()
    {
        var tenant = Guid.NewGuid();
        var ok = EmitHostingEventActivity.BuildTammaEvent(HostingEvents.SetupCompleted, 7, "acme/app", "apply", tenant, null);
        ok.Status.Should().Be("success");
        ok.Tags["mode"].Should().Be("apply");
        ok.Tags["tenantId"].Should().Be(tenant.ToString("D"));
        EmitHostingEventActivity.BuildTammaEvent(HostingEvents.SecretMissing, 0, "acme/app", "", null, null)
            .Status.Should().Be("error");
    }
}
