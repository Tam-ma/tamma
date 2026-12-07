using System.Text.Json;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.AgentDispatch;
using Tamma.Api.Services;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Orchestrator;
using Tamma.Core.Documents.Channels;
using Tamma.Data.Entities;

namespace Tamma.Api.Tests.Orchestrator;

/// <summary>
/// Port of Tamma Desktop #578 (the Orchestrator asks the person in the main chat): the runner
/// agent's question reaches the tenant's Orchestrator, which routes it by rule, with no model
/// call, to the main chat of each admin or owner who can see the repository. Each chat turn
/// then reads the person's open questions from the stream, so the person's answer, days later,
/// re-runs the held step through <c>workflow_control</c>.
/// </summary>
[TestFixture]
public class OrchestratorAgentQuestionTests
{
    private static readonly AgentQuestionAsked Question =
        new("acme/app", "tamma/issue-7", "adl-7-task-0", 7, "Redis or Postgres for the session cache?");

    [Test]
    public async Task TheQuestion_GoesToEachAdminWhoCanSeeTheRepository_ByRule_WithNoModelCall()
    {
        var rig = new OrchestratorTestHarness.Rig();
        var (ann, bo) = (Guid.NewGuid(), Guid.NewGuid());
        rig.AudienceResolver.Setup(a => a.EligibleAudienceAsync(
                It.Is<TaskRef>(t => t.TenantId == rig.TenantId && t.RepoKey == "acme/app" && t.IssueId == "7"), "admin"))
            .ReturnsAsync(new[] { new AudienceMember(ann, "admin"), new AudienceMember(bo, "owner") });

        await rig.Instance.HandleAgentQuestionAsync(Question);

        rig.Runner.CallCount.Should().Be(0, "an agent's question is the person's: routed by rule");
        rig.SentToUsers.Select(s => s.Message.UserId).Should().Equal(ann, bo);
        rig.SentToUsers.Should().OnlyContain(s => s.TenantId == rig.TenantId && s.Message.Direction == "agent->user");
        var text = rig.SentToUsers[0].Message.Text;
        text.Should().Contain("Redis or Postgres for the session cache?").And.Contain("issue #7 in acme/app").And.Contain("stop");
        rig.SentToUsers[0].Message.ConversationId
            .Should().Be(OrchestratorAgentInstance.AgentQuestionConversationId(rig.TenantId, "adl-7-task-0", ann))
            .And.NotBe(rig.SentToUsers[1].Message.ConversationId, "each person has their own conversation");

        var decision = rig.EmittedEvents.Should().ContainSingle(e => e.Type == OrchestratorEvents.DecisionMade).Subject;
        using var data = JsonDocument.Parse(decision.Data);
        data.RootElement.GetProperty("kind").GetString().Should().Be("agent_question");
        data.RootElement.GetProperty("routing").GetString().Should().Be("person");
        using var tags = JsonDocument.Parse(decision.Tags);
        tags.RootElement.GetProperty("correlationId").GetString().Should().Be("adl-7-task-0");
        tags.RootElement.GetProperty("tenantId").GetString().Should().Be(rig.TenantId.ToString("D"));
    }

    [Test]
    public async Task WithNobodyToAsk_NothingIsSent_AndTheDecisionIsUnrouted()
    {
        var rig = new OrchestratorTestHarness.Rig();
        rig.AudienceResolver.Setup(a => a.EligibleAudienceAsync(It.IsAny<TaskRef>(), "admin"))
            .ReturnsAsync(Array.Empty<AudienceMember>());

        await rig.Instance.HandleAgentQuestionAsync(Question);

        rig.SentToUsers.Should().BeEmpty();
        var decision = rig.EmittedEvents.Should().ContainSingle(e => e.Type == OrchestratorEvents.DecisionMade).Subject;
        JsonDocument.Parse(decision.Data).RootElement.GetProperty("routing").GetString().Should().Be("unrouted");
    }

    [Test]
    public async Task ThePersonsAnswerInChat_ReRunsTheHeldStep_AsThatPerson()
    {
        var rig = new OrchestratorTestHarness.Rig();
        var person = Guid.NewGuid();
        var now = DateTime.UtcNow;
        rig.Events.Setup(e => e.QueryAsync(rig.TenantId, AgentQuestionEventTypes.Asked, null, It.IsAny<int>()))
            .ReturnsAsync(new List<DomainEvent>
            {
                Asked("adl-7-task-0", "acme/app", "tamma/issue-7", "Redis or Postgres?", now.AddMinutes(-5)),
                Asked("adl-8-task-0", "acme/app", "tamma/issue-8", "Answered already?", now.AddMinutes(-9)),
                Asked("adl-9-task-0", "acme/secret", "tamma/issue-9", "Hidden repo?", now.AddMinutes(-3)),
            });
        rig.Events.Setup(e => e.QueryAsync(rig.TenantId, AgentQuestionEventTypes.Answered, null, It.IsAny<int>()))
            .ReturnsAsync(new List<DomainEvent> { Answered("adl-8-task-0", now.AddMinutes(-8)) });
        rig.AudienceResolver.Setup(a => a.CanSeeAsync(person, It.Is<TaskRef>(t => t.RepoKey == "acme/app"))).ReturnsAsync(true);
        rig.AudienceResolver.Setup(a => a.CanSeeAsync(person, It.Is<TaskRef>(t => t.RepoKey == "acme/secret"))).ReturnsAsync(false);
        rig.Elsa.Setup(e => e.RerunAgentRunAsync(rig.TenantId.ToString("D"), "acme/app", "tamma/issue-7", "adl-7-task-0",
                person.ToString("D"), "reply", "Postgres; we already run it."))
            .ReturnsAsync(new MergeApprovalResumeResult(true, false, "wf-7"));

        rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn(
            "Done: the agent goes on with Postgres.",
            ToolCalls: new[]
            {
                new ScriptedTurnRunner.ScriptedToolCall("workflow_control", """
                    {"verb":"resume","agentRun":{"repository":"acme/app","branchName":"tamma/issue-7","sessionId":"adl-7-task-0"},
                     "answer":"reply","note":"Postgres; we already run it."}
                    """),
            }));

        await rig.Instance.HandleConversationAsync(
            person,
            new AgentConversationMessage(OrchestratorAgentInstance.AgentQuestionConversationId(rig.TenantId, "adl-7-task-0", person),
                person, "user->agent", "Postgres; we already run it."),
            allowWriteVerbs: true);

        var context = rig.Runner.RecordedRequests.Should().ContainSingle().Subject.Messages
            .Where(m => m.Role == "user").Select(m => m.Content?.ToString() ?? string.Empty).Last();
        context.Should().Contain("sessionId=\"adl-7-task-0\"").And.Contain("Redis or Postgres?");
        context.Should().NotContain("Answered already?", "an answered question is not open");
        context.Should().NotContain("Hidden repo?", "only repositories the person can see");
        context.Should().EndWith("Postgres; we already run it.");
        rig.Runner.ExecutedToolResults.Should().ContainSingle().Which.Success.Should().BeTrue();
        rig.Elsa.Verify(e => e.RerunAgentRunAsync(rig.TenantId.ToString("D"), "acme/app", "tamma/issue-7", "adl-7-task-0",
            person.ToString("D"), "reply", "Postgres; we already run it."), Times.Once);
    }

    [Test]
    public async Task WithNoOpenQuestion_TheTurnIsThePersonsTextAlone()
    {
        var rig = new OrchestratorTestHarness.Rig();
        var person = Guid.NewGuid();
        rig.Events.Setup(e => e.QueryAsync(rig.TenantId, AgentQuestionEventTypes.Asked, null, It.IsAny<int>()))
            .ReturnsAsync(new List<DomainEvent>());
        rig.Runner.Enqueue(new ScriptedTurnRunner.ScriptedTurn("Hello."));

        await rig.Instance.HandleConversationAsync(person, new AgentConversationMessage(Guid.NewGuid(), person, "user->agent", "Hi"));

        rig.Runner.RecordedRequests.Single().Messages.Where(m => m.Role == "user").Last().Content?.ToString().Should().Be("Hi");
    }

    private static DomainEvent Asked(string session, string repo, string branch, string question, DateTime at) => new()
    {
        Type = AgentQuestionEventTypes.Asked,
        Tags = JsonSerializer.Serialize(new { correlationId = session, repository = repo, branchName = branch }),
        Data = JsonSerializer.Serialize(new { question }),
        CreatedAt = at,
    };

    private static DomainEvent Answered(string session, DateTime at) => new()
    {
        Type = AgentQuestionEventTypes.Answered,
        Tags = JsonSerializer.Serialize(new { correlationId = session }),
        Data = "{}",
        CreatedAt = at,
    };
}
