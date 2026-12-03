using System.Reflection;
using Elsa.Workflows.Activities.Flowchart.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Debug;
using Tamma.Core.Debugging;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>Structure of <c>debug-by-environment</c> and <c>debug-without-data</c>.</summary>
[TestFixture]
public class DebugFlowWorkflowTests
{
    private Flowchart _env = null!;
    private Flowchart _dwd = null!;

    [SetUp]
    public void SetUp()
    {
        _env = WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(new DebugByEnvironmentWorkflow()));
        _dwd = WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(new DebugWithoutDataWorkflow()));
    }

    private static List<string> Ports(Flowchart f, string id)
        => f.Connections.Where(c => c.Source.Activity.Id == id).Select(c => c.Source.Port ?? "").ToList();

    private static string? Target(Flowchart f, string id, string? port = null)
        => f.Connections
            .Where(c => c.Source.Activity.Id == id && (port is null || c.Source.Port == port))
            .Select(c => WorkflowTestHelper.ResolvedTargetId(f, c))
            .FirstOrDefault();

    private static HashSet<string> Reachable(Flowchart f, string id, string? port)
    {
        var seen = new HashSet<string>();
        var queue = new Queue<string>();
        foreach (var c in f.Connections.Where(c => c.Source.Activity.Id == id && (port is null || c.Source.Port == port)))
            if (c.Target.Activity.Id is { } t && seen.Add(t)) queue.Enqueue(t);
        while (queue.Count > 0)
        {
            var next = queue.Dequeue();
            foreach (var c in f.Connections.Where(c => c.Source.Activity.Id == next))
                if (c.Target.Activity.Id is { } t && seen.Add(t)) queue.Enqueue(t);
        }
        return seen;
    }

    private static string Source(string file)
        => File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory,
            "..", "..", "..", "..", "..", "src", "Tamma.ElsaServer", "Workflows", file));

    [Test]
    public void DefinitionIds()
    {
        WorkflowTestHelper.BuildWorkflow(new DebugByEnvironmentWorkflow()).Object.DefinitionId.Should().Be("debug-by-environment");
        WorkflowTestHelper.BuildWorkflow(new DebugWithoutDataWorkflow()).Object.DefinitionId.Should().Be("debug-without-data");
    }

    [Test]
    public void BothSuspendOnlyOnAgentRuns()
    {
        foreach (var t in new[] { typeof(DebugByEnvironmentWorkflow), typeof(DebugWithoutDataWorkflow) })
            t.GetCustomAttribute<ResumeBehaviorAttribute>()!.SuspendActivities.Should().Equal(typeof(WaitForAgentRunActivity));
    }

    [Test]
    public void Environment_RoutesLocalToReproduce_OthersToTelemetry()
    {
        Target(_env, "DebugFirstStep", DebugFlows.Step.Reproduce).Should().Be("ReproduceLocally");
        Target(_env, "DebugFirstStep", DebugFlows.Step.Telemetry).Should().Be("MayAttach");
        Target(_env, "MayAttach", "False").Should().Be("EmitAttachDenied");
    }

    [Test]
    public void Telemetry_IsAReadOnlyDevopsRun_OnTheBaseBranch()
    {
        var run = _env.Activities.OfType<WaitForAgentRunActivity>().Single(a => a.Id == "CollectTelemetry");
        run.Task.Expression!.Value.Should().Be(DebugFlows.InvestigateTask);
        var src = Source("DebugByEnvironmentWorkflow.cs");
        src.Should().Contain("AgentRole.Devops.ToWire()").And.Contain("AgentAction.CollectTelemetry.ToWire()");
        src.Should().NotContain("AgentProvider", "steps name roles, never providers");
    }

    [Test]
    public void AfterTelemetry_RoutesEveryStep()
    {
        Target(_env, "AfterTelemetry", DebugFlows.Step.Diagnose).Should().Be("EmitTelemetryCollected");
        Target(_env, "AfterTelemetry", DebugFlows.Step.WithoutData).Should().Be("EmitTelemetryCollected");
        Target(_env, "AfterTelemetry", DebugFlows.Step.NoTelemetry).Should().Be("SetNoTelemetry");
        Target(_env, "AfterTelemetry", DebugFlows.Step.Leak).Should().Be("SetTelemetryLeak");
        Target(_env, "AfterTelemetry", DebugFlows.Step.Failed).Should().Be("SetTelemetryFailed");
        Target(_env, "IsProdEvidence", "True").Should().Be("DebugWithoutData");
        Target(_env, "IsProdEvidence", "False").Should().Be("DiagnoseWithDebugging");
    }

    [Test]
    public void NoTelemetryAndLeaks_FileAFinding_AndNeverDiagnose()
    {
        foreach (var start in new[] { "SetNoTelemetry", "SetTelemetryLeak" })
        {
            var after = Reachable(_env, start, null);
            after.Should().Contain("FileEnvDebugFinding");
            after.Should().NotContain("DiagnoseWithDebugging");
            after.Should().NotContain("DebugWithoutData");
        }
    }

    [Test]
    public void Prod_NeverReachesAttachOrReproduceInTheRunner()
    {
        // The prod route goes telemetry → debug-without-data → debugging. The runner
        // reproduce step is only reached from the local branch.
        Reachable(_env, "DebugWithoutData", null).Should().NotContain("ReproduceLocally");
        Reachable(_env, "AfterTelemetry", null).Should().NotContain("ReproduceLocally");
    }

    [Test]
    public void EveryAgentRunOutcomeIsRouted()
    {
        foreach (var id in new[] { "CollectTelemetry", "ReproduceLocally" })
            Ports(_env, id).Should().BeEquivalentTo(new[] { "Received", "Timeout", "Failed" });
        foreach (var id in new[] { "RebuildPath", "GenerateFakeData", "WriteRegressionTest" })
            Ports(_dwd, id).Should().BeEquivalentTo(new[] { "Received", "Timeout", "Failed" });
    }

    [Test]
    public void LocalReproduce_TriesTwice_ThenAPerson()
    {
        Target(_env, "LocalReproduced", "TryAgain").Should().Be("EmitReproduceTryFailed");
        Target(_env, "EmitReproduceTryFailed").Should().Be("ReproduceLocally");
        Target(_env, "LocalReproduced", "Reproduced").Should().Be("EmitReproduced");
        Target(_env, "EmitReproduced").Should().Be("DiagnoseWithDebugging");
        Target(_env, "LocalReproduced", "GiveUp").Should().Be("SetNotReproduced");
        DebugFlows.MaxReproduceTries.Should().Be(2);
    }

    [Test]
    public void TestWritingRuns_MustCommit()
    {
        // A run that pushed nothing wrote no test: it is never a pass.
        _env.Activities.OfType<WaitForAgentRunActivity>().Single(a => a.Id == "ReproduceLocally").CommitSha.Should().NotBeNull();
        _dwd.Activities.OfType<WaitForAgentRunActivity>().Single(a => a.Id == "WriteRegressionTest").CommitSha.Should().NotBeNull();
        Source("DebugByEnvironmentWorkflow.cs").Should().Contain("r?.Reproduced == true && committed");
        Source("DebugWithoutDataWorkflow.cs").Should().Contain("runOk.Get(ctx) && !string.IsNullOrWhiteSpace(runCommit.Get(ctx))");
    }

    [Test]
    public void Diagnosis_IsTheExistingDebuggingWorkflow()
    {
        var src = Source("DebugByEnvironmentWorkflow.cs");
        src.Should().Contain("WorkflowDefinitionId = new(\"debugging\")");
        src.Should().Contain("\"BugInvestigation\"");
    }

    [Test]
    public void EveryRunEndsWithOneCompletedEvent()
    {
        Target(_env, "EmitEnvCompleted").Should().Be("SetDebugByEnvironmentOutputs");
        foreach (var start in new[] { "SetResolved", "SetEscalated", "SetNoBranch", "SetWithoutDataFailed", "SetReproduceRunFailed" })
            Reachable(_env, start, null).Should().Contain("EmitEnvCompleted");
    }

    [Test]
    public void WithoutData_LeakCheckComesFirst_AndALeakNeverRuns()
    {
        Target(_dwd, "HasEvidenceAndBranch", "True").Should().Be("EvidenceClean");
        Target(_dwd, "EvidenceClean", "False").Should().Be("SetLeak");
        Target(_dwd, "EvidenceClean", "True").Should().Be("EmitReproStarted");
        var afterLeak = Reachable(_dwd, "EvidenceClean", "False");
        afterLeak.Should().Contain("EmitRedactionLeak").And.Contain("FileDebugFinding");
        afterLeak.Should().NotContain("RebuildPath").And.NotContain("GenerateFakeData");
    }

    [Test]
    public void WithoutData_RolesAndSteps()
    {
        var src = Source("DebugWithoutDataWorkflow.cs");
        src.Should().Contain("AgentRole.Developer.ToWire(), AgentAction.PlanDebugging.ToWire()");
        src.Should().Contain("AgentRole.Tester.ToWire(), AgentAction.GenerateTestData.ToWire()");
        src.Should().Contain("AgentRole.Tester.ToWire(), AgentAction.WriteRegressionTest.ToWire()");
        _dwd.Activities.OfType<WaitForAgentRunActivity>().Single(a => a.Id == "RebuildPath")
            .Task.Expression!.Value.Should().Be(DebugFlows.InvestigateTask);
        Target(_dwd, "Reproduced", "Reproduced").Should().Be("WriteRegressionTest");
        Target(_dwd, "Reproduced", "TryAgain").Should().Be("EmitReproTryFailed");
        Target(_dwd, "EmitReproTryFailed").Should().Be("GenerateFakeData");
        Target(_dwd, "Reproduced", "GiveUp").Should().Be("SetNotReproduced");
        Target(_dwd, "EnoughSignal", "NotEnough").Should().Be("SetNoSignal");
    }

    [Test]
    public void WithoutData_EndsWithSuccessOrFailedEvent()
    {
        Target(_dwd, "SetReproduced").Should().Be("EmitReproSuccess");
        foreach (var start in new[] { "SetLeak", "SetNoInput", "SetNoSignal", "SetRebuildFailed", "SetNotReproduced", "SetGenerateFailed", "SetRegressionFailed" })
        {
            var after = Reachable(_dwd, start, null);
            after.Should().Contain("EmitReproFailed");
            after.Should().NotContain("EmitReproSuccess");
        }
    }

    [Test]
    public void Events_CarryNoEvidence()
    {
        // The event data never names the evidence, the symptom or an agent's free text.
        foreach (var file in new[] { "DebugByEnvironmentWorkflow.cs", "DebugWithoutDataWorkflow.cs" })
        {
            var src = Source(file);
            foreach (var block in EventBlocks(src))
            {
                block.Should().NotContain("evidence.Get", $"{file}: events carry no evidence");
                block.Should().NotContain("symptom.Get", $"{file}: events carry no symptom text");
                block.Should().NotContain("reproduction.Get").And.NotContain("reproNotes.Get").And.NotContain("missingSignal.Get(ctx) ?");
            }
        }
    }

    [Test]
    public void EventTags_HoldTheEnvironment_AndNoData()
    {
        var evt = EmitDebugFlowEventActivity.BuildTammaEvent(DebugFlowEvents.RedactionLeak, 5, "o/r", "", null, null);
        evt.Tags["environment"].Should().Be("prod");
        evt.Status.Should().Be("error");
        EmitDebugFlowEventActivity.BuildTammaEvent(DebugFlowEvents.EnvSelected, 5, "o/r", "dev", null, null).Status.Should().Be("success");
    }

    private static IEnumerable<string> EventBlocks(string src)
    {
        var i = 0;
        while ((i = src.IndexOf("Event(\"", i, StringComparison.Ordinal)) >= 0)
        {
            var end = src.IndexOf(");", i, StringComparison.Ordinal);
            yield return src[i..end];
            i = end;
        }
    }
}
