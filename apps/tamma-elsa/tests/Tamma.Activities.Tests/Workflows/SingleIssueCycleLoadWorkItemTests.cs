using Elsa.Workflows.Activities.Flowchart.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// The load step sits before validation; a failed issue read ends the cycle through
/// CYCLE.STEP_FAILED → ReportError without the "Cannot process this issue" / tamma-error
/// comment (the issue may not exist).
/// </summary>
[TestFixture]
public class SingleIssueCycleLoadWorkItemTests
{
    private Flowchart _flowchart = null!;

    [SetUp]
    public void SetUp()
    {
        var builder = WorkflowTestHelper.BuildWorkflow(new SingleIssueCycleWorkflow());
        _flowchart = WorkflowTestHelper.GetFlowchart(builder);
    }

    private bool HasEdge(string sourceId, string targetId, string? port = null)
        => _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == sourceId &&
            WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == targetId &&
            (port == null || c.Source.Port == port));

    [Test]
    public void LoadRunsBeforeValidation()
    {
        HasEdge("ReadRepoConventions", "LoadWorkItem").Should().BeTrue();
        HasEdge("ReadRepoConventions", "ValidateWorkItem").Should().BeFalse();
        HasEdge("LoadWorkItem", "ValidateWorkItem", "Ready").Should().BeTrue();
    }

    [Test]
    public void LoadFailure_ReportsError_WithoutCommentingOnTheIssue()
    {
        HasEdge("LoadWorkItem", "EmitLoadFailed", "Failed").Should().BeTrue();
        HasEdge("EmitLoadFailed", "ReportError").Should().BeTrue();
        _flowchart.Connections
            .Where(c => c.Source.Activity.Id is "LoadWorkItem" or "EmitLoadFailed")
            .Select(c => WorkflowTestHelper.ResolvedTargetId(_flowchart, c))
            .Should().NotContain(new[] { "NotifyInvalid", "NotifyError" });
    }
}
