using System.Text.Json;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Orchestrator;
using Tamma.Api.Services.Orchestrator.Tools;

namespace Tamma.Api.Tests.Chat;

/// <summary>
/// Port of Tamma Desktop #578: the person answers the runner agent's question in the main
/// chat. The Orchestrator's <c>workflow_control resume</c> with <c>agentRun</c> re-runs the
/// held step through the same engine hold as <c>POST /api/adl/agent-run/rerun</c>. The
/// answerer is the acting chat user (never an argument), who must be an admin or owner able to
/// see the repository (the people the endpoint admits), and the Orchestrator never answers for
/// a person.
/// </summary>
[TestFixture]
public sealed class ChatAgentQuestionAnswerTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid User = Guid.NewGuid();

    private const string Answer = """
        {
            "verb": "resume",
            "agentRun": { "repository": "acme/app", "branchName": "tamma/issue-7", "sessionId": "adl-7-task-0" },
            "answer": "Reply",
            "note": "Redis, through the existing cache client.",
            "requestedBy": "someone-else"
        }
        """;

    private static WorkflowControlTool Tool(IElsaWorkflowService elsa, ITaskAudienceResolver? audience, Guid? actingUser)
        => new(
            new OrchestratorToolContext(
                TenantId: Tenant, UserId: null, ActingUserId: actingUser, DecisionSessionId: null,
                CorrelationId: $"chat:{Guid.NewGuid():D}", AllowWriteVerbs: true),
            elsa,
            audienceResolver: audience);

    /// <summary>The repository's admins and owners: <see cref="User"/> among them, or someone else.</summary>
    private static Mock<ITaskAudienceResolver> Audience(bool canAnswer)
    {
        var audience = new Mock<ITaskAudienceResolver>(MockBehavior.Strict);
        audience.Setup(a => a.EligibleAudienceAsync(It.Is<TaskRef>(t => t.TenantId == Tenant && t.RepoKey == "acme/app"), "admin"))
            .ReturnsAsync(new[] { new AudienceMember(canAnswer ? User : Guid.NewGuid(), "admin") });
        return audience;
    }

    [Test]
    public async Task APersonsReply_ReRunsTheHeldStep_AsTheActingUser()
    {
        var elsa = new Mock<IElsaWorkflowService>(MockBehavior.Strict);
        elsa.Setup(e => e.RerunAgentRunAsync(Tenant.ToString("D"), "acme/app", "tamma/issue-7", "adl-7-task-0",
                User.ToString("D"), "reply", "Redis, through the existing cache client."))
            .ReturnsAsync(new MergeApprovalResumeResult(true, false, "wf-1"));

        var res = await Tool(elsa.Object, Audience(true).Object, User).ExecuteAsync("c1", Answer);

        res.Success.Should().BeTrue(res.Output);
        using var output = JsonDocument.Parse(res.Output);
        output.RootElement.GetProperty("requestedBy").GetString().Should().Be(User.ToString("D"), "the answerer is the chat user, never an argument");
        output.RootElement.GetProperty("answer").GetString().Should().Be("reply");
        elsa.VerifyAll();
    }

    [Test]
    public async Task Stop_NeedsNoWords()
    {
        var elsa = new Mock<IElsaWorkflowService>(MockBehavior.Strict);
        elsa.Setup(e => e.RerunAgentRunAsync(Tenant.ToString("D"), "acme/app", "tamma/issue-7", "adl-7-task-0",
                User.ToString("D"), "stop", null))
            .ReturnsAsync(new MergeApprovalResumeResult(true, false, "wf-1"));

        var res = await Tool(elsa.Object, Audience(true).Object, User).ExecuteAsync("c1", """
            {"verb":"resume","agentRun":{"repository":"acme/app","branchName":"tamma/issue-7","sessionId":"adl-7-task-0"},"answer":"stop"}
            """);

        res.Success.Should().BeTrue(res.Output);
        elsa.VerifyAll();
    }

    [Test]
    public async Task AUserWhoIsNotAnAdminOrOwnerOfTheRepository_IsRefused_AndNothingIsReRun()
    {
        var elsa = new Mock<IElsaWorkflowService>(MockBehavior.Strict);

        var res = await Tool(elsa.Object, Audience(false).Object, User).ExecuteAsync("c1", Answer);

        res.Success.Should().BeFalse();
        res.Output.Should().Contain("not authorized");
    }

    [Test]
    public async Task WithNoAudienceCheck_TheAnswerIsRefused()
    {
        var res = await Tool(new Mock<IElsaWorkflowService>(MockBehavior.Strict).Object, null, User).ExecuteAsync("c1", Answer);

        res.Success.Should().BeFalse();
        res.Output.Should().Contain("refused");
    }

    [Test]
    public async Task TheOrchestratorOnItsOwn_CannotAnswerForAPerson()
    {
        var res = await Tool(new Mock<IElsaWorkflowService>(MockBehavior.Strict).Object, Audience(true).Object, actingUser: null)
            .ExecuteAsync("c1", Answer);

        res.Success.Should().BeFalse();
        res.Output.Should().Contain("Only a person answers");
    }

    [TestCase("""{"verb":"resume","agentRun":{"repository":"acme/app","branchName":"tamma/issue-7","sessionId":"adl-7-task-0"},"answer":"reply","note":"  \t "}""", "needs the person's words")]
    [TestCase("""{"verb":"resume","agentRun":{"repository":"acme/app","branchName":"tamma/issue-7","sessionId":"adl-7-task-0"},"answer":"approve","note":"x"}""", "answer must be")]
    [TestCase("""{"verb":"resume","agentRun":{"repository":"acme/app","branchName":"tamma/issue-7","sessionId":"adl-7-task-0"},"answer":"skip"}""", "answer must be reply or stop")]
    [TestCase("""{"verb":"resume","agentRun":{"repository":"acme/app","branchName":"tamma/issue-7","sessionId":"adl-7-task-0"},"answer":"alternative","note":"use yarn"}""", "answer must be reply or stop")]
    [TestCase("""{"verb":"resume","agentRun":{"repository":"acme/app","sessionId":"adl-7-task-0"},"answer":"stop"}""", "needs repository, branchName and sessionId")]
    [TestCase("""{"verb":"resume","agentRun":"acme/app","answer":"stop"}""", "must be an object")]
    public async Task ABadAnswer_IsRefused_AndNothingIsReRun(string args, string error)
    {
        var res = await Tool(new Mock<IElsaWorkflowService>(MockBehavior.Strict).Object, Audience(true).Object, User).ExecuteAsync("c1", args);

        res.Success.Should().BeFalse();
        res.Output.Should().Contain(error);
    }

    [Test]
    public async Task NoRunHeld_IsSaid()
    {
        var elsa = new Mock<IElsaWorkflowService>(MockBehavior.Strict);
        elsa.Setup(e => e.RerunAgentRunAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(new MergeApprovalResumeResult(false, true, null));

        var res = await Tool(elsa.Object, Audience(true).Object, User).ExecuteAsync("c1", Answer);

        res.Success.Should().BeFalse();
        res.Output.Should().Contain("run_not_held");
    }

    [Test]
    public async Task ANullAgentRun_IsAnOrdinaryResume()
    {
        var elsa = new Mock<IElsaWorkflowService>();
        var res = await Tool(elsa.Object, Audience(true).Object, User).ExecuteAsync("c1", """
            {"verb":"resume","instanceId":"wf-9","agentRun":null}
            """);

        res.Output.Should().NotContain("agentRun");
        elsa.Verify(e => e.RerunAgentRunAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>()), Times.Never);
    }
}
