using System.Reflection;
using Elsa.Workflows.Activities.Flowchart.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Docs;
using Tamma.Core.Docs;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

[TestFixture]
public class DocsTaskWorkflowTests
{
    private Flowchart _flowchart = null!;

    [SetUp]
    public void SetUp()
        => _flowchart = WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(new DocsTaskWorkflow()));

    private List<string> Ports(string id)
        => _flowchart.Connections.Where(c => c.Source.Activity.Id == id).Select(c => c.Source.Port ?? "").ToList();

    private string? Target(string id, string? port = null)
        => _flowchart.Connections
            .Where(c => c.Source.Activity.Id == id && (port is null || c.Source.Port == port))
            .Select(c => WorkflowTestHelper.ResolvedTargetId(_flowchart, c))
            .FirstOrDefault();

    private HashSet<string> Reachable(string id, string port)
    {
        var seen = new HashSet<string>();
        var queue = new Queue<string>();
        foreach (var c in _flowchart.Connections.Where(c => c.Source.Activity.Id == id && c.Source.Port == port))
            if (c.Target.Activity.Id is { } t && seen.Add(t)) queue.Enqueue(t);
        while (queue.Count > 0)
        {
            var next = queue.Dequeue();
            foreach (var c in _flowchart.Connections.Where(c => c.Source.Activity.Id == next))
                if (c.Target.Activity.Id is { } t && seen.Add(t)) queue.Enqueue(t);
        }
        return seen;
    }

    [Test]
    public void DefinitionId_IsDocsTask()
        => WorkflowTestHelper.BuildWorkflow(new DocsTaskWorkflow()).Object.DefinitionId.Should().Be(DocsTaskWorkflow.DefinitionId);

    [Test]
    public void SuspendsOnlyOnAgentRuns()
    {
        var attr = typeof(DocsTaskWorkflow).GetCustomAttribute<ResumeBehaviorAttribute>();
        attr.Should().NotBeNull();
        attr!.SuspendActivities.Should().Equal(typeof(WaitForAgentRunActivity));
    }

    [Test]
    public void TaskMode_Writes_ImpactMode_ReviewsFirst()
    {
        Target("DocsNextStep", DocsWork.Step.Write).Should().Be("PrepareDocsWrite");
        Target("DocsNextStep", DocsWork.Step.Review).Should().Be("ResolveDocsReviewPrompt");
        DocsWork.FirstStep(DocsWork.ModeTask).Should().Be(DocsWork.Step.Write);
        DocsWork.FirstStep(DocsWork.ModeImpact).Should().Be(DocsWork.Step.Review);
    }

    [Test]
    public void Writer_IsATechWriterAgentRun_NamingNoProvider()
    {
        var write = _flowchart.Activities.OfType<WaitForAgentRunActivity>().Single(a => a.Id == "WriteDocs");
        write.Role.Expression.Should().NotBeNull();
        var review = _flowchart.Activities.OfType<ResolveReviewPromptActivity>().Single();
        review.Id.Should().Be("ResolveDocsReviewPrompt");
        // The steps name roles and actions; the provider is the runner's default.
        var source = File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory,
            "..", "..", "..", "..", "..", "src", "Tamma.ElsaServer", "Workflows", "DocsTaskWorkflow.cs"));
        source.Should().NotContain("AgentProvider");
        source.Should().Contain("AgentRole.TechWriter").And.Contain("AgentAction.ReviewDocs");
    }

    [Test]
    public void EveryAgentRunOutcomeIsRouted()
    {
        Ports("WriteDocs").Should().BeEquivalentTo(new[] { "Received", "Timeout", "Failed" });
        Ports("ReviewDocs").Should().BeEquivalentTo(new[] { "Received", "Timeout", "Failed" });
        Ports("ResolveDocsReviewPrompt").Should().BeEquivalentTo(new[] { "Resolved", "Failed" });
        Target("WriteDocs", "Timeout").Should().Be("SetDocsWriteFailed");
        Target("ReviewDocs", "Timeout").Should().Be("DocsReviewNoVerdict");
        Target("ResolveDocsReviewPrompt", "Failed").Should().Be("DocsReviewNoVerdict");
    }

    [Test]
    public void WritesAndReviewsLoopBackToOneHeader()
    {
        Target("EmitDocsWritten").Should().Be("DocsNextStep");
        Target("EmitDocsReviewed").Should().Be("DocsNextStep");
    }

    [Test]
    public void NextStep_RoutesEveryStep()
    {
        Target("DocsNextStep", DocsWork.Step.Write).Should().Be("PrepareDocsWrite");
        Target("DocsNextStep", DocsWork.Step.Approved).Should().Be("SetDocsApproved");
        Target("DocsNextStep", DocsWork.Step.NotNeeded).Should().Be("SetDocsNotNeeded");
        Target("DocsNextStep", DocsWork.Step.NeedsHuman).Should().Be("SetDocsNeedsHuman");
        Target("DocsNextStep", DocsWork.Step.Failed).Should().Be("SetDocsReviewFailed");
    }

    [Test]
    public void UndoneDocs_FileAnIssue_DoneDocsDoNot()
    {
        Target("SetDocsNeedsHuman").Should().Be("FileDocsIssue");
        Target("SetDocsReviewFailed").Should().Be("FileDocsIssue");
        Target("EmitDocsWriteFailed").Should().Be("FileDocsIssue");
        Reachable("DocsNextStep", DocsWork.Step.Approved).Should().NotContain("FileDocsIssue");
        Reachable("DocsNextStep", DocsWork.Step.NotNeeded).Should().NotContain("FileDocsIssue");
        Target("FileDocsIssue", "Success").Should().Be("EmitDocsIssueFiled");
        Target("FileDocsIssue", "Failure").Should().Be("EmitDocsIssueFailed");
        // Filed or not, undone docs are said on the pull request.
        Target("EmitDocsIssueFiled").Should().Be("PostDocsUndone");
        Target("EmitDocsIssueFailed").Should().Be("PostDocsUndone");
        Target("PostDocsUndone", "Posted").Should().Be("EmitDocsCompleted");
        Target("PostDocsUndone", "Failed").Should().Be("EmitDocsCompleted");
        Reachable("DocsNextStep", DocsWork.Step.Approved).Should().NotContain("PostDocsUndone");
    }

    [Test]
    public void EveryPathEndsWithTheOutputs()
    {
        foreach (var start in new[] { ("DocsNextStep", DocsWork.Step.Approved), ("DocsNextStep", DocsWork.Step.NeedsHuman), ("WriteDocs", "Failed") })
            Reachable(start.Item1, start.Item2).Should().Contain(new[] { "EmitDocsCompleted", "SetDocsTaskOutputs", "FinishDocsTask" });
    }

    [Test]
    public void IsDone_OnlyForApprovedOrNotNeeded()
    {
        DocsTaskWorkflow.IsDone(DocsWork.Status.Approved).Should().BeTrue();
        DocsTaskWorkflow.IsDone(DocsWork.Status.NotNeeded).Should().BeTrue();
        DocsTaskWorkflow.IsDone(DocsWork.Status.NeedsHuman).Should().BeFalse();
        DocsTaskWorkflow.IsDone(DocsWork.Status.Failed).Should().BeFalse();
    }

    [Test]
    public void WriteSessionId_UsesTheCycleTaskSession_ForAPlannedDocsTask()
    {
        // Re-entry correlates task runs by adl-{issue}-task-{index}: the docs commit counts as that task's work.
        DocsTaskWorkflow.WriteSessionId("adl-42-docs-abc", 42, 3, 0).Should().Be("adl-42-task-3");
        DocsTaskWorkflow.WriteSessionId("adl-42-docs-abc", 42, 3, 1).Should().Be("adl-42-task-3");
        DocsTaskWorkflow.WriteSessionId("adl-42-docs-abc", 42, -1, 0).Should().Be("adl-42-docs-abc-w1");
        DocsTaskWorkflow.WriteSessionId("adl-42-docs-abc", 42, -1, 1).Should().Be("adl-42-docs-abc-w2");
    }

    [Test]
    public void SessionPrefix_IsUniquePerRun()
        => DocsTaskWorkflow.SessionPrefix(42, "0123-4567-89ab-cdef").Should().Be("adl-42-docs-0123456789ab");

    [Test]
    public void DocsEvent_CarriesTheDcbTags()
    {
        var tenant = Guid.NewGuid();
        var evt = EmitDocsEventActivity.BuildTammaEvent(DocsEvents.WrittenFailed, 42, 7, "acme/web", tenant,
            EmitDocsEventActivity.ParseData("""{"mode":"task"}"""));
        evt.EventType.Should().Be("DOCS.WRITTEN.FAILED");
        evt.Status.Should().Be("error");
        evt.Tags["issueNumber"].Should().Be("42");
        evt.Tags["prNumber"].Should().Be("7");
        evt.Tags["repository"].Should().Be("acme/web");
        evt.Tags["tenantId"].Should().Be(tenant.ToString("D"));
        evt.Data.Should().ContainKey("mode");

        EmitDocsEventActivity.BuildTammaEvent(DocsEvents.ImpactChecked, 42, 0, "acme/web", null, null)
            .Status.Should().Be("success");
    }
}
