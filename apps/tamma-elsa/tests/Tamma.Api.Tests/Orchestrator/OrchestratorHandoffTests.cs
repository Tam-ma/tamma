using System.Text.Json;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services;
using Tamma.Api.Services.Orchestrator;
using Tamma.Core.Documents.Channels;
using Tamma.Data.Entities;

namespace Tamma.Api.Tests.Orchestrator;

/// <summary>
/// Orchestrator audit items 1, 3 and 4: a model that takes over reads the context, fresh events and
/// each open dispatched workflow with where it is and its initial task, before its next turn, and
/// nothing restarts; dispatches are recorded and tagged; an acceptance turn does not hold up
/// escalations and guidance.
/// </summary>
[TestFixture]
public class OrchestratorHandoffTests
{
    [Test]
    public async Task SwitchingTheModel_WithTwoOpenDispatchedWorkflows_HandsBothSnapshotsAndInitialTasksToTheNextTurn()
    {
        var rig = new OrchestratorTestHarness.Rig();
        var config = new MutableConfig(rig, OrchestratorAgentDefaults.Config with { Provider = "anthropic", Model = "model-a" });
        SeedDispatched(rig, ("wf-plan-1", "plan-generation", "{\"issue\":\"Add login\"}"), ("wf-cycle-2", "single-issue-cycle", "{\"issue\":\"Fix crash on save\"}"));
        rig.Elsa.Setup(e => e.GetWorkflowStatusAsync("wf-plan-1"))
            .ReturnsAsync(new WorkflowStatus { InstanceId = "wf-plan-1", Status = "Running", CurrentActivity = "ReviewPlan" });
        rig.Elsa.Setup(e => e.GetWorkflowStatusAsync("wf-cycle-2"))
            .ReturnsAsync(new WorkflowStatus { InstanceId = "wf-cycle-2", Status = "Suspended", CurrentActivity = "TddForTask" });

        var seen = new List<string>();
        rig.Runner.Enqueue(r => { seen.Add(Text(r)); return new ScriptedTurnRunner.ScriptedTurn("first answer"); });
        rig.Runner.Enqueue(r => { seen.Add(Text(r)); return new ScriptedTurnRunner.ScriptedTurn("second answer"); });

        await rig.Instance.HandleGuidanceAsync(Query("Which task is next?"));
        seen[0].Should().NotContain(OrchestratorHandoff.Marker, "the first turn has nothing to hand over");

        config.Set(config.Current with { Provider = "openai", Model = "model-b" });
        await rig.Instance.HandleGuidanceAsync(Query("Status?"));

        var input = seen[1];
        input.Should().Contain(OrchestratorHandoff.Marker).And.Contain("anthropic/model-a").And.Contain("openai/model-b");
        input.Should().Contain("wf-plan-1").And.Contain("ReviewPlan").And.Contain("Add login");
        input.Should().Contain("wf-cycle-2").And.Contain("TddForTask").And.Contain("Fix crash on save");
        input.IndexOf(OrchestratorHandoff.Marker, StringComparison.Ordinal)
            .Should().BeLessThan(input.IndexOf("Status?", StringComparison.Ordinal), "the handoff comes before the waiting message");

        rig.Elsa.Verify(e => e.StartWorkflowAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>()), Times.Never, "nothing restarts");
        var handedOff = rig.EmittedEvents.Should().ContainSingle(e => e.Type == OrchestratorEvents.SessionHandedOff).Subject;
        JsonDocument.Parse(handedOff.Data!).RootElement.GetProperty("openWorkflows").GetInt32().Should().Be(2);
    }

    [Test]
    public async Task AFinishedWorkflow_IsNotHandedOver_AndTheSameModelIsNotHandedOverAgain()
    {
        var rig = new OrchestratorTestHarness.Rig();
        var config = new MutableConfig(rig, OrchestratorAgentDefaults.Config with { Model = "model-a" });
        SeedDispatched(rig, ("wf-done", "plan-generation", "{}"));
        rig.Elsa.Setup(e => e.GetWorkflowStatusAsync("wf-done")).ReturnsAsync(new WorkflowStatus { Status = "Finished" });
        var seen = new List<string>();
        for (var i = 0; i < 3; i++)
            rig.Runner.Enqueue(r => { seen.Add(Text(r)); return new ScriptedTurnRunner.ScriptedTurn("ok"); });

        await rig.Instance.HandleGuidanceAsync(Query("one"));
        config.Set(config.Current with { Model = "model-b" });
        await rig.Instance.HandleGuidanceAsync(Query("two"));
        await rig.Instance.HandleGuidanceAsync(Query("three"));

        seen[1].Should().Contain("Open dispatched workflows (0)").And.NotContain("wf-done");
        rig.EmittedEvents.Count(e => e.Type == OrchestratorEvents.SessionHandedOff).Should().Be(1);
        seen[2].Split(OrchestratorHandoff.Marker).Length.Should().Be(2, "one handoff message, not one per turn");
    }

    [Test]
    public async Task AUserChat_StartsWithTheStreamBootstrap_AndGetsTheHandoff()
    {
        var rig = new OrchestratorTestHarness.Rig();
        rig.Events.Setup(e => e.QueryEventsAsync(
                It.IsAny<Guid>(), "ORCHESTRATOR.", true, It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<DateTimeOffset?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<bool>()))
            .ReturnsAsync((new List<DomainEvent> { new() { Type = "ORCHESTRATOR.DECISION.MADE", Data = "{\"note\":\"accepted plan 7\"}" } }, (int?)1));
        await rig.Instance.StartOrRehydrateAsync();
        var config = new MutableConfig(rig, OrchestratorAgentDefaults.Config with { Model = "model-a" });
        var user = Guid.NewGuid();
        var seen = new List<string>();
        for (var i = 0; i < 2; i++)
            rig.Runner.Enqueue(r => { seen.Add(Text(r)); return new ScriptedTurnRunner.ScriptedTurn("ok"); });

        await rig.Instance.HandleConversationAsync(user, new AgentConversationMessage(Guid.NewGuid(), user, "user->agent", "hi"));
        seen[0].Should().Contain("accepted plan 7", "a chat starts with the stream bootstrap");

        config.Set(config.Current with { Model = "model-b" });
        await rig.Instance.HandleConversationAsync(user, new AgentConversationMessage(Guid.NewGuid(), user, "user->agent", "and now?"));
        seen[1].Should().Contain(OrchestratorHandoff.Marker);
    }

    [Test]
    public async Task ADispatch_IsRecordedWithItsInitialTask_AndTaggedWithTheWorkflowInstance()
    {
        var rig = new OrchestratorTestHarness.Rig();
        rig.Events.Setup(e => e.QueryAsync(rig.TenantId, It.IsAny<string?>(), null, It.IsAny<int>()))
            .ReturnsAsync(new List<DomainEvent>());
        rig.Elsa.Setup(e => e.StartWorkflowAsync("plan-generation", It.IsAny<Dictionary<string, object>>())).ReturnsAsync("wf-new-9");
        rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn(
            FinalResponse: "{\"routing\":\"disposition\",\"disposition\":\"resolved\",\"note\":\"n\",\"reasoningSummary\":\"r\"}",
            ToolCalls: new[]
            {
                new ScriptedTurnRunner.ScriptedToolCall("workflow_control",
                    """{"verb":"dispatch","workflowName":"plan-generation","input":{"issue":"Add search"}}"""),
            }));

        await rig.Instance.HandleEscalationAsync(new EscalationRaised("esc-1", "rounds_exhausted", "[]", "issue-4", null));

        var dispatched = rig.EmittedEvents.Should().ContainSingle(e => e.Type == OrchestratorEvents.WorkflowDispatched).Subject;
        JsonDocument.Parse(dispatched.Tags!).RootElement.GetProperty("workflowInstanceId").GetString().Should().Be("wf-new-9");
        var data = JsonDocument.Parse(dispatched.Data!).RootElement;
        data.GetProperty("workflowName").GetString().Should().Be("plan-generation");
        data.GetProperty("initialTask").GetString().Should().Contain("Add search");
        var invoked = rig.EmittedEvents.Single(e => e.Type == OrchestratorEvents.ToolInvoked);
        JsonDocument.Parse(invoked.Tags!).RootElement.GetProperty("workflowInstanceId").GetString().Should().Be("wf-new-9");
    }

    [Test]
    public async Task AnAcceptanceTurn_RunsOffTheInboxLoop_SoGuidanceIsAnsweredWhileItRuns()
    {
        var rig = new OrchestratorTestHarness.Rig();
        var acceptanceGate = new TaskCompletionSource();
        var acceptanceStarted = new TaskCompletionSource();
        rig.Runner.Enqueue(_ =>
        {
            acceptanceStarted.TrySetResult();
            acceptanceGate.Task.Wait(TimeSpan.FromSeconds(20));
            return new ScriptedTurnRunner.ScriptedTurn(
                "{\"routing\":\"decide-self\",\"decision\":{\"kind\":\"escalate\",\"reason\":\"acceptor_judgment\",\"detail\":\"d\"},\"reasoningSummary\":\"r\"}");
        });
        rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn("guidance answer"));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var loop = Task.Run(() => rig.Instance.RunAsync(cts.Token));
        await rig.Inbox.EnqueueAsync(Item(rig, new AcceptanceRequested(OrchestratorTestHarness.MakeRequest())), cts.Token);
        await acceptanceStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await rig.Inbox.EnqueueAsync(Item(rig, Query("Can I continue?")), cts.Token);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (rig.GuidanceReplies.Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        var answeredWhileAcceptanceRan = rig.GuidanceReplies.Count == 1;

        acceptanceGate.SetResult();
        cts.Cancel();
        try { await loop; } catch (OperationCanceledException) { }

        answeredWhileAcceptanceRan.Should().BeTrue("guidance is not queued behind a running acceptance turn");
    }

    // ── harness ──────────────────────────────────────────────────────────

    private static OrchestratorInboxItem Item(OrchestratorTestHarness.Rig rig, ChannelMessage message)
        => new(Guid.NewGuid(), rig.TenantId, message, DateTimeOffset.UtcNow);

    private static GuidanceQuery Query(string question) => new(Guid.NewGuid(), "corr-1", question, null);

    private static string Text(OrchestratorTurnRequest request) => string.Join("\n---\n", request.Messages.Select(m => $"{m.Role}: {m.Content}"));

    private static void SeedDispatched(OrchestratorTestHarness.Rig rig, params (string Id, string Name, string Task)[] workflows)
    {
        var rows = workflows.Select(w => new DomainEvent
        {
            Type = OrchestratorEvents.WorkflowDispatched,
            TenantId = rig.TenantId,
            Tags = JsonSerializer.Serialize(new { workflowInstanceId = w.Id }),
            Data = JsonSerializer.Serialize(new { workflowInstanceId = w.Id, workflowName = w.Name, initialTask = w.Task }),
        }).ToList();
        rig.Events.Setup(e => e.QueryEventsAsync(
                It.IsAny<Guid>(), OrchestratorEvents.WorkflowDispatched, false, It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<DateTimeOffset?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<bool>()))
            .ReturnsAsync((rows, (int?)rows.Count));
    }

    /// <summary>The tenant's Orchestrator config, changeable between turns (a config update).</summary>
    private sealed class MutableConfig
    {
        public OrchestratorAgentConfig Current { get; private set; }

        public MutableConfig(OrchestratorTestHarness.Rig rig, OrchestratorAgentConfig initial)
        {
            Current = initial;
            rig.ConfigService.Setup(c => c.ResolveForTenantAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new ResolvedOrchestratorConfig(Current, "tenant", 1, DateTimeOffset.UtcNow));
        }

        public void Set(OrchestratorAgentConfig next) => Current = next;
    }
}
