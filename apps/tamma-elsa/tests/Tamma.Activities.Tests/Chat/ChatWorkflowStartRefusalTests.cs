using System.Text.Json;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Chat;
using Tamma.Api.Services.Git;
using Tamma.Api.Services.Orchestrator.Tools;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Activities.Tests.Chat;

/// <summary>
/// Refusals of a model's workflow start: a dispatch whose <c>input</c> is not an object is refused,
/// not started without it, and every refusal on a chat user's turn is in the chat audit trail
/// (<c>CHAT.WORKFLOW.REFUSED</c>), including the early ones.
/// </summary>
[TestFixture]
public sealed class ChatWorkflowStartRefusalTests
{
    private const string Repo = "acme/web";

    private static (ChatWorkflowInitiationService Service, Mock<IWorkflowInitiationAuthorizer> Authorizer,
        Mock<IElsaWorkflowService> Elsa, Mock<IEventRepository> Events, List<DomainEvent> Appended) Service()
    {
        var appended = new List<DomainEvent>();
        var authorizer = new Mock<IWorkflowInitiationAuthorizer>(MockBehavior.Strict);
        var elsa = new Mock<IElsaWorkflowService>(MockBehavior.Strict);
        var events = new Mock<IEventRepository>(MockBehavior.Strict);
        events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>()))
            .Callback<DomainEvent>(evt => appended.Add(evt))
            .ReturnsAsync((DomainEvent evt) => evt);
        return (new ChatWorkflowInitiationService(authorizer.Object, elsa.Object, events.Object), authorizer, elsa, events, appended);
    }

    private static OrchestratorToolContext ChatTurn(Guid tenant, Guid user, Guid conversation) => new(
        TenantId: tenant, UserId: null, ActingUserId: user, DecisionSessionId: null,
        CorrelationId: $"chat:{conversation:D}", AllowWriteVerbs: true);

    private static OrchestratorToolContext OrchestratorTurn(Guid tenant) => new(
        TenantId: tenant, UserId: null, ActingUserId: null, DecisionSessionId: null,
        CorrelationId: null, AllowWriteVerbs: true);

    private static JsonElement Data(DomainEvent e) => JsonDocument.Parse(e.Data).RootElement.Clone();
    private static JsonElement Tags(DomainEvent e) => JsonDocument.Parse(e.Tags).RootElement.Clone();

    // ── B: input that is not an object ──────────────────────────────────────

    [TestCase("\"issueNumber=42\"")]
    [TestCase("[42]")]
    [TestCase("42")]
    [TestCase("true")]
    public async Task A_chat_dispatch_whose_input_is_not_an_object_is_refused_and_recorded(string input)
    {
        var tenant = Guid.NewGuid();
        var user = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var (svc, authorizer, elsa, events, appended) = Service();
        // Wired as the tool catalog wires it: the initiation service and the event store.
        var tool = new WorkflowControlTool(ChatTurn(tenant, user, conversation), elsa.Object, svc, events: events.Object);

        var res = await tool.ExecuteAsync("c1",
            $$"""{"verb":"dispatch","workflowName":"issue-triage","repo":"{{Repo}}","input":{{input}}}""");

        res.Success.Should().BeFalse("an input that can't be read must not start the workflow without it");
        res.Output.Should().Contain("input must be a JSON object");
        authorizer.VerifyNoOtherCalls();
        elsa.VerifyNoOtherCalls();
        var refused = appended.Should().ContainSingle(e => e.Type == ChatEvents.WorkflowRefused).Subject;
        Data(refused).GetProperty("workflowName").GetString().Should().Be("issue-triage");
        Data(refused).GetProperty("reason").GetString().Should().Contain("input must be a JSON object");
        Tags(refused).GetProperty("conversationId").GetString().Should().Be(conversation.ToString("D"));
        refused.TenantId.Should().Be(tenant);
    }

    [Test]
    public async Task An_orchestrator_dispatch_whose_input_is_not_an_object_is_refused()
    {
        var elsa = new Mock<IElsaWorkflowService>(MockBehavior.Strict);
        var repoAuth = new Mock<IGitRepoAuthorizer>(MockBehavior.Strict);
        var tool = new WorkflowControlTool(OrchestratorTurn(Guid.NewGuid()), elsa.Object, repoAuthorizer: repoAuth.Object);

        var res = await tool.ExecuteAsync("c1",
            $$"""{"verb":"dispatch","workflowName":"issue-triage","repo":"{{Repo}}","input":"anything"}""");

        res.Success.Should().BeFalse();
        res.Output.Should().Contain("input must be a JSON object");
        elsa.VerifyNoOtherCalls();
        repoAuth.VerifyNoOtherCalls();
    }

    [TestCase("\"anything\"", "input must be a JSON object", TestName = "An orchestrator dispatch with a non-object input is recorded")]
    [TestCase("{\"acceptanceRulesJson\":\"{}\"}", "acceptanceRulesJson", TestName = "An orchestrator dispatch with a policy input is recorded")]
    public async Task An_orchestrator_refusal_is_recorded_with_its_tenant(string input, string reasonPart)
    {
        var tenant = Guid.NewGuid();
        var appended = new List<DomainEvent>();
        var events = new Mock<IEventRepository>(MockBehavior.Strict);
        events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>()))
            .Callback<DomainEvent>(evt => appended.Add(evt))
            .ReturnsAsync((DomainEvent evt) => evt);
        var elsa = new Mock<IElsaWorkflowService>(MockBehavior.Strict);
        var repoAuth = new Mock<IGitRepoAuthorizer>(MockBehavior.Strict);
        var tool = new WorkflowControlTool(OrchestratorTurn(tenant), elsa.Object, repoAuthorizer: repoAuth.Object, events: events.Object);

        var res = await tool.ExecuteAsync("c1",
            $$"""{"verb":"dispatch","workflowName":"issue-triage","repo":"{{Repo}}","input":{{input}}}""");

        res.Success.Should().BeFalse();
        elsa.VerifyNoOtherCalls();
        var refused = appended.Should().ContainSingle(e => e.Type == Tamma.Api.Endpoints.TenantWorkflowStartEndpoints.StartRefusedEvent).Subject;
        refused.TenantId.Should().Be(tenant);
        Data(refused).GetProperty("definitionId").GetString().Should().Be("issue-triage");
        Data(refused).GetProperty("reason").GetString().Should().Contain(reasonPart);
        Tags(refused).GetProperty("repository").GetString().Should().Be(Repo);
        JsonDocument.Parse(refused.Metadata).RootElement.GetProperty("eventSource").GetString().Should().Be("orchestrator");
    }

    [Test]
    public async Task An_orchestrator_refusal_that_cannot_be_recorded_is_still_refused()
    {
        var events = new Mock<IEventRepository>();
        events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>())).ThrowsAsync(new InvalidOperationException("store down"));
        var elsa = new Mock<IElsaWorkflowService>(MockBehavior.Strict);
        var logger = new Mock<Microsoft.Extensions.Logging.ILogger>();
        logger.Setup(l => l.IsEnabled(It.IsAny<Microsoft.Extensions.Logging.LogLevel>())).Returns(true);
        var tool = new WorkflowControlTool(OrchestratorTurn(Guid.NewGuid()), elsa.Object, events: events.Object, logger: logger.Object);

        var res = await tool.ExecuteAsync("c1",
            $$"""{"verb":"dispatch","workflowName":"issue-triage","repo":"{{Repo}}","input":"x"}""");

        res.Success.Should().BeFalse();
        res.Output.Should().Contain("input must be a JSON object");
        logger.Verify(l => l.Log(Microsoft.Extensions.Logging.LogLevel.Warning, It.IsAny<Microsoft.Extensions.Logging.EventId>(),
            It.IsAny<It.IsAnyType>(), It.Is<Exception>(e => e.Message == "store down"), It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once, "a lost refusal record is logged");
    }

    [TestCase("")]
    [TestCase(",\"input\":null")]
    [TestCase(",\"input\":{}")]
    public async Task A_dispatch_with_no_input_or_an_empty_one_still_starts(string inputPart)
    {
        var tenant = Guid.NewGuid();
        var (svc, authorizer, elsa, _, appended) = Service();
        authorizer.Setup(a => a.AuthorizeAsync(It.IsAny<Guid>(), tenant, Repo, "issue-triage", It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkflowInitiationDecision.Allow());
        elsa.Setup(e => e.StartWorkflowAsync("issue-triage", It.IsAny<Dictionary<string, object>>())).ReturnsAsync("wf-1");
        var tool = new WorkflowControlTool(ChatTurn(tenant, Guid.NewGuid(), Guid.NewGuid()), elsa.Object, svc);

        var res = await tool.ExecuteAsync("c1",
            $$"""{"verb":"dispatch","workflowName":"issue-triage","repo":"{{Repo}}"{{inputPart}}}""");

        res.Success.Should().BeTrue(res.Output);
        appended.Should().ContainSingle(e => e.Type == ChatEvents.WorkflowInitiated);
    }

    // ── C: early refusals are recorded ──────────────────────────────────────

    [Test]
    public async Task A_start_with_no_acting_user_is_refused_and_recorded()
    {
        var tenant = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var (svc, authorizer, elsa, _, appended) = Service();

        var res = await svc.InitiateAsync(new ChatWorkflowInitiationRequest(
            TenantId: tenant, UserId: Guid.Empty, WorkflowName: "issue-triage", RepoFullName: Repo,
            ConversationId: conversation, TurnId: Guid.NewGuid()));

        res.Allowed.Should().BeFalse();
        res.RefusalReason.Should().Contain("userId is required");
        authorizer.VerifyNoOtherCalls();
        elsa.VerifyNoOtherCalls();
        var refused = appended.Should().ContainSingle(e => e.Type == ChatEvents.WorkflowRefused).Subject;
        Data(refused).GetProperty("reason").GetString().Should().Contain("userId is required");
        Data(refused).GetProperty("workflowName").GetString().Should().Be("issue-triage");
        Tags(refused).GetProperty("conversationId").GetString().Should().Be(conversation.ToString("D"));
        refused.TenantId.Should().Be(tenant);
    }

    [TestCase("")]
    [TestCase("   ")]
    public async Task A_start_with_no_workflow_name_is_refused_and_recorded(string workflowName)
    {
        var user = Guid.NewGuid();
        var (svc, authorizer, elsa, _, appended) = Service();

        var res = await svc.InitiateAsync(new ChatWorkflowInitiationRequest(
            TenantId: Guid.NewGuid(), UserId: user, WorkflowName: workflowName, RepoFullName: Repo,
            ConversationId: Guid.NewGuid(), TurnId: Guid.NewGuid()));

        res.Allowed.Should().BeFalse();
        res.RefusalReason.Should().Contain("workflowName is required");
        authorizer.VerifyNoOtherCalls();
        elsa.VerifyNoOtherCalls();
        var refused = appended.Should().ContainSingle(e => e.Type == ChatEvents.WorkflowRefused).Subject;
        Data(refused).GetProperty("reason").GetString().Should().Contain("workflowName is required");
        Tags(refused).GetProperty("userId").GetString().Should().Be(user.ToString("D"));
    }

    [Test]
    public async Task A_chat_dispatch_with_no_initiation_service_is_refused_and_recorded()
    {
        var tenant = Guid.NewGuid();
        var user = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var appended = new List<DomainEvent>();
        var events = new Mock<IEventRepository>(MockBehavior.Strict);
        events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>()))
            .Callback<DomainEvent>(evt => appended.Add(evt))
            .ReturnsAsync((DomainEvent evt) => evt);
        var elsa = new Mock<IElsaWorkflowService>(MockBehavior.Strict);
        var tool = new WorkflowControlTool(ChatTurn(tenant, user, conversation), elsa.Object, events: events.Object);

        var res = await tool.ExecuteAsync("c1",
            $$"""{"verb":"dispatch","workflowName":"issue-triage","repo":"{{Repo}}","issueId":"acme/web#3"}""");

        res.Success.Should().BeFalse();
        res.Output.Should().Contain("not configured");
        elsa.VerifyNoOtherCalls();
        var refused = appended.Should().ContainSingle(e => e.Type == ChatEvents.WorkflowRefused).Subject;
        Data(refused).GetProperty("reason").GetString().Should().Contain("not configured");
        Data(refused).GetProperty("repo").GetString().Should().Be(Repo);
        Tags(refused).GetProperty("userId").GetString().Should().Be(user.ToString("D"));
        Tags(refused).GetProperty("conversationId").GetString().Should().Be(conversation.ToString("D"));
        Tags(refused).GetProperty("issueId").GetString().Should().Be("acme/web#3");
        refused.TenantId.Should().Be(tenant);
    }
}
