using System.Reflection;
using Elsa.Workflows.Activities.Flowchart.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.Access;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Policy;
using Tamma.Core.Access;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>Structure of <c>server-access</c> and <c>user-data-access</c>.</summary>
[TestFixture]
public class AccessFlowWorkflowTests
{
    private Flowchart _server = null!;
    private Flowchart _data = null!;

    [SetUp]
    public void SetUp()
    {
        _server = WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(new ServerAccessWorkflow()));
        _data = WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(new UserDataAccessWorkflow()));
    }

    private IEnumerable<Flowchart> Both => new[] { _server, _data };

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
        WorkflowTestHelper.BuildWorkflow(new ServerAccessWorkflow()).Object.DefinitionId.Should().Be("server-access");
        WorkflowTestHelper.BuildWorkflow(new UserDataAccessWorkflow()).Object.DefinitionId.Should().Be("user-data-access");
    }

    [Test]
    public void BothSuspendOnTheApprovalAndTheAgentRun()
    {
        foreach (var t in new[] { typeof(ServerAccessWorkflow), typeof(UserDataAccessWorkflow) })
            t.GetCustomAttribute<ResumeBehaviorAttribute>()!.SuspendActivities
                .Should().BeEquivalentTo(new[] { typeof(WaitForAgentRunActivity), typeof(WaitForAccessApprovalActivity) });
    }

    [Test]
    public void Gates_UseTheirOwnKeys_AndEveryEdgeIsWired()
    {
        _server.Activities.OfType<CheckActionGateActivity>().Single().ActionKey.Expression!.Value.Should().Be("effect:shell.open");
        _data.Activities.OfType<CheckActionGateActivity>().Single().ActionKey.Expression!.Value.Should().Be("effect:user-data.access");
        foreach (var f in Both)
        {
            Ports(f, "CheckAccessGate").Should().BeEquivalentTo(CheckActionGateActivity.Edges);
            Target(f, "CheckAccessGate", CheckActionGateActivity.EdgeDenied).Should().Be("SetAccessGateDenied");
            Target(f, "CheckAccessGate", CheckActionGateActivity.EdgeRequiresHuman).Should().Be("AskAccessApproval");
            Target(f, "CheckAccessGate", CheckActionGateActivity.EdgeAutomated).Should().Be("AccessOpensAlone");
        }
    }

    [Test]
    public void AnInvalidRequest_NeverReachesTheGateOrTheSession()
    {
        foreach (var f in Both)
        {
            var after = Reachable(f, "AccessRequestValid", "False");
            after.Should().NotContain("CheckAccessGate").And.NotContain("RunAccessSession").And.NotContain("AskAccessApproval");
        }
    }

    [Test]
    public void ADeniedGate_NeverReachesTheSession()
    {
        foreach (var f in Both)
            Reachable(f, "CheckAccessGate", CheckActionGateActivity.EdgeDenied).Should().NotContain("RunAccessSession");
    }

    [Test]
    public void ARejection_NeverReachesTheSession()
    {
        foreach (var f in Both)
        {
            Target(f, "AccessApproved", "True").Should().Be("EmitAccessApproved");
            Target(f, "EmitAccessApproved").Should().Be("RunAccessSession");
            Reachable(f, "AccessApproved", "False").Should().NotContain("RunAccessSession");
            Reachable(f, "AskAccessApproval", "Failed").Should().NotContain("RunAccessSession");
        }
    }

    [Test]
    public void TheSessionIsOnlyReachedThroughTheGate_AndAPersonOrTheAutoRow()
    {
        foreach (var f in Both)
        {
            Target(f, "AccessOpensAlone", "True").Should().Be("RunAccessSession");
            Target(f, "AccessOpensAlone", "False").Should().Be("AskAccessApproval");
        }
    }

    [Test]
    public void AnUnreadableGate_IsNeverAGrant()
        => Source("ServerAccessWorkflow.cs").Should().Contain("gateOutcome.Get(ctx) != CheckActionGateActivity.OutcomeUnavailable");

    [Test]
    public void UserData_NeverOpensAlone()
    {
        var src = Source("ServerAccessWorkflow.cs");
        src.Should().Contain("OpensAlone: _ => false");
        src.Should().Contain("OpensAlone: AccessFlows.ServerOpensAlone");
    }

    [Test]
    public void SessionRuns_AreReadOnlyOnGit_AndNameRolesNotProviders()
    {
        foreach (var f in Both)
        {
            var run = f.Activities.OfType<WaitForAgentRunActivity>().Single();
            run.Task.Expression!.Value.Should().Be(AccessFlows.RunnerTask);
            AccessFlows.RunnerTask.Should().Be("investigate");
            Ports(f, "RunAccessSession").Should().BeEquivalentTo(new[] { "Received", "Timeout", "Failed" });
        }
        var src = Source("ServerAccessWorkflow.cs");
        src.Should().Contain("AgentRole.Devops.ToWire()").And.Contain("AgentAction.AccessServer.ToWire()");
        src.Should().Contain("AgentRole.Developer.ToWire()").And.Contain("AgentAction.AccessUserData.ToWire()");
        src.Should().NotContain("AgentProvider", "steps name roles, never providers");
    }

    [Test]
    public void AfterTheSession_EveryStepIsRouted()
    {
        foreach (var f in Both)
        {
            Target(f, "AfterAccessSession", AccessFlows.Step.Done).Should().Be("EmitAccessOpened");
            Target(f, "AfterAccessSession", AccessFlows.Step.Blocked).Should().Be("EmitAccessBlocked");
            Target(f, "AfterAccessSession", AccessWorkflowBase.Alert).Should().Be("EmitAccessCloseFailed");
            Target(f, "AfterAccessSession", AccessFlows.Step.Failed).Should().Be("EmitAccessFailed");
            Reachable(f, "AfterAccessSession", AccessFlows.Step.Blocked).Should().Contain("FileAccessFinding");
            Reachable(f, "AfterAccessSession", AccessWorkflowBase.Alert).Should().Contain("FileAccessFinding");
        }
    }

    [Test]
    public void EventsUseEachFlowsOwnNames()
    {
        var serverTypes = _server.Activities.OfType<EmitAccessEventActivity>().Select(e => e.EventType.Expression!.Value!.ToString()).ToList();
        var dataTypes = _data.Activities.OfType<EmitAccessEventActivity>().Select(e => e.EventType.Expression!.Value!.ToString()).ToList();
        serverTypes.Should().Contain(new[] { ServerAccessEvents.Requested, ServerAccessEvents.Opened, ServerAccessEvents.CommandRun, ServerAccessEvents.Closed, ServerAccessEvents.CloseFailed });
        dataTypes.Should().Contain(new[] { UserDataAccessEvents.Requested, UserDataAccessEvents.Granted, UserDataAccessEvents.QueryRun, UserDataAccessEvents.Closed, UserDataAccessEvents.RevokeFailed });
        serverTypes.Should().NotContain(t => t!.StartsWith("USER_DATA."));
        dataTypes.Should().NotContain(t => t!.StartsWith("SHELL."));
    }

    [Test]
    public void EventPayloads_NeverCarryTheTargetReasonOrReport()
    {
        // The event data lambdas live in AccessWorkflowBase; none may read the target, the
        // reason, the summary or the raw report.
        var src = Source("ServerAccessWorkflow.cs");
        foreach (var line in src.Split('\n').Where(l => l.Contains("ctx => new() {")))
        {
            line.Should().NotContain("target.Get").And.NotContain("why.Get").And.NotContain("summary.Get").And.NotContain("runReport.Get");
        }
    }
}
