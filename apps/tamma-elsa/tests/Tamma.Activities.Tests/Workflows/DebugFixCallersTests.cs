using Elsa.Workflows.Activities.Flowchart.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Debugging;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// The callers of <c>debugging</c> see its real result: a fix committed to the branch and
/// verified by CI on that commit, or an escalation with its reason. Also: CI reports the commit
/// it ran on, and the SaaS fix checklist is the Desktop one.
/// </summary>
[TestFixture]
public class DebugFixCallersTests
{
    private static Flowchart Build(Elsa.Workflows.WorkflowBase w)
        => WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(w));

    private static string? Target(Flowchart f, string id, string? port = null)
        => f.Connections
            .Where(c => c.Source.Activity.Id == id && (port is null || c.Source.Port == port))
            .Select(c => WorkflowTestHelper.ResolvedTargetId(f, c))
            .FirstOrDefault();

    private static string Source(string file)
        => File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory,
            "..", "..", "..", "..", "..", "src", "Tamma.ElsaServer", "Workflows", file));

    private static readonly Dictionary<string, object> Escalated = new()
    {
        ["success"] = false,
        ["escalationReason"] = DebugFixRun.Reason.CiShaMismatch,
        ["escalationDetail"] = "CI passed on 000000000000, not on the fix commit abc123",
    };

    [Test]
    public void CiRetry_RunsCiAgainOnlyWhenTheDebuggerResolved()
    {
        var f = Build(new CiWithDebugRetryWorkflow());

        Target(f, "DispatchCiDebugging").Should().Be("CiDebuggerResolved");
        Target(f, "CiDebuggerResolved", "True").Should().Be("DispatchTestingPipeline");
        Target(f, "CiDebuggerResolved", "False").Should().Be("CiRetryFinishDebugEscalated",
            "an escalation stops with its reason instead of re-running CI on an unchanged branch");
        Source("CiWithDebugRetryWorkflow.cs").Should().Contain("DebuggingWorkflow.DescribeEscalation(debugResult.Get(ctx))");
    }

    [Test]
    public void TddRetry_ReportsTheDebuggersReason()
    {
        TddWithDebugRetryWorkflow.BuildEscalationDetail(Escalated, "3 tests failed")
            .Should().Be("ci-sha-mismatch: CI passed on 000000000000, not on the fix commit abc123. Last TDD error: 3 tests failed");
        Source("TddWithDebugRetryWorkflow.cs").Should().Contain("!DebuggingWorkflow.IsResolved(debugResult.Get(ctx))");
    }

    [Test]
    public void BothRetries_FileTheFixRunAgainstTheirIssue()
    {
        Source("CiWithDebugRetryWorkflow.cs").Should().Contain("[\"issueNumber\"] = issueNumber.Get(ctx)");
        Source("TddWithDebugRetryWorkflow.cs").Should().Contain("[\"issueNumber\"] = issueNumber.Get(ctx)");
    }

    [Test]
    public void EnvironmentDebugging_HandsItsCommittedTestToDebugging_AndReportsWhyItEscalated()
    {
        var src = Source("DebugByEnvironmentWorkflow.cs");
        src.Should().Contain("[\"regressionTestFilesJson\"] = reproFilesJson.Get(ctx)")
            .And.Contain("[\"regressionCommitSha\"] = reproCommit.Get(ctx)")
            .And.Contain("DebuggingWorkflow.IsResolved(debugResult.Get(ctx))")
            .And.Contain("DebuggingWorkflow.DescribeEscalation(debugResult.Get(ctx))");
        Source("DebugWithoutDataWorkflow.cs").Should().Contain("OutputName = new(\"regressionCommitSha\")")
            .And.Contain("OutputName = new(\"regressionTestFilesJson\")");
    }

    [Test]
    public void TestingPipeline_OutputsTheCommitEachCiRunRanOn()
    {
        var f = Build(new TestingWorkflow());

        Target(f, "StoreCIResults").Should().Be("SetOutputHeadSha");
        Target(f, "SetOutputHeadSha").Should().Be("SetOutputCiConclusion");
        Target(f, "SetOutputCiConclusion").Should().Be("EmitResultsReceived");
        Target(f, "StoreRetryResults").Should().Be("SetOutputRetryHeadSha");
        Target(f, "SetOutputRetryHeadSha").Should().Be("SetOutputRetryCiConclusion");
        Target(f, "SetOutputRetryCiConclusion").Should().Be("EmitRetryResultsReceived");
    }

    [Test]
    public void TheSaasFixChecklist_IsTheDesktopOne()
    {
        DesktopDebugPolicy.RequiredChecks[DesktopDebugPolicy.Fix].Report.Should().Equal(DebugChecklist.FixReport);
        DesktopDebugPolicy.RequiredChecks[DesktopDebugPolicy.Fix].MustRun.Should().Equal(DebugChecklist.FixMustRun);
        DesktopDebugPolicy.RequiredChecks[DesktopDebugPolicy.Verify].Report.Should().Equal(DebugChecklist.VerifyReport);
        DesktopDebugPolicy.RequiredChecks[DesktopDebugPolicy.Verify].MustRun.Should().Equal(DebugChecklist.VerifyMustRun);
        DesktopDebugPolicy.MaskingCodes.Should().BeEquivalentTo(DebugChecklist.MaskingCodes);
    }
}
