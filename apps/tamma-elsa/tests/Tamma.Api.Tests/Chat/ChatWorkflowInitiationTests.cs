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

namespace Tamma.Api.Tests.Chat;

[TestFixture]
public sealed class ChatWorkflowInitiationTests
{
    [Test]
    public async Task Authorized_initiation_stamps_server_derived_initiatedBy_and_emits_WORKFLOW_INITIATED()
    {
        var tenantId = Guid.NewGuid();
        var actingUser = Guid.NewGuid();
        var spoofedUser = Guid.NewGuid();
        var convId = Guid.NewGuid();
        var turnId = Guid.NewGuid();

        Dictionary<string, object>? capturedInput = null;
        var appended = new List<DomainEvent>();

        var authorizer = new Mock<IWorkflowInitiationAuthorizer>(MockBehavior.Strict);
        authorizer.Setup(a => a.AuthorizeAsync(actingUser, tenantId, "acme/web", "single-issue-cycle", It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkflowInitiationDecision.Allow());

        var elsa = new Mock<IElsaWorkflowService>(MockBehavior.Strict);
        elsa.Setup(e => e.StartWorkflowAsync("single-issue-cycle", It.IsAny<Dictionary<string, object>>()))
            .Callback<string, Dictionary<string, object>>((_, inp) => capturedInput = inp)
            .ReturnsAsync("wf-inst-99");

        var events = new Mock<IEventRepository>(MockBehavior.Strict);
        events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>()))
            .Callback<DomainEvent>(evt => appended.Add(evt))
            .ReturnsAsync((DomainEvent evt) => evt);

        var svc = new ChatWorkflowInitiationService(authorizer.Object, elsa.Object, events.Object);
        var res = await svc.InitiateAsync(new ChatWorkflowInitiationRequest(
            TenantId: tenantId,
            UserId: actingUser,
            WorkflowName: "single-issue-cycle",
            RepoFullName: "acme/web",
            ConversationId: convId,
            TurnId: turnId,
            Input: new Dictionary<string, object>
            {
                // Attempt to spoof initiatedBy from LLM tool args — MUST be overwritten!
                ["initiatedBy"] = spoofedUser.ToString("D"),
                ["issueNumber"] = 42,
            },
            IssueId: "acme/web#42"));

        res.Allowed.Should().BeTrue();
        res.WorkflowInstanceId.Should().Be("wf-inst-99");

        capturedInput.Should().NotBeNull();
        capturedInput!["initiatedBy"].Should().Be(actingUser.ToString("D"));
        capturedInput["conversationId"].Should().Be(convId.ToString("D"));
        capturedInput["chatTurnId"].Should().Be(turnId.ToString("D"));
        capturedInput["tenantId"].Should().Be(tenantId.ToString("D"));
        capturedInput["issueNumber"].Should().Be(42);

        appended.Should().ContainSingle(e => e.Type == ChatEvents.WorkflowInitiated);
        var evt = appended.Single();
        using var tags = JsonDocument.Parse(evt.Tags);
        tags.RootElement.GetProperty("initiatedBy").GetString().Should().Be(actingUser.ToString("D"));
        tags.RootElement.GetProperty("conversationId").GetString().Should().Be(convId.ToString("D"));
        tags.RootElement.GetProperty("turnId").GetString().Should().Be(turnId.ToString("D"));
        tags.RootElement.GetProperty("issueId").GetString().Should().Be("acme/web#42");
    }

    // The chat model builds the dispatch input, so it must not set acceptance policy: a
    // prompt-injected model could otherwise pass rules that let the orchestrator accept a document
    // a person should accept. The rules key is dropped (any letter case), the lifecycle falls back
    // to the system defaults with the shipped floor, and the INITIATED event records the drop.
    [Test]
    public async Task Chat_dispatch_drops_model_supplied_acceptance_rules()
    {
        var tenantId = Guid.NewGuid();
        var actingUser = Guid.NewGuid();
        Dictionary<string, object>? capturedInput = null;
        var appended = new List<DomainEvent>();

        var authorizer = new Mock<IWorkflowInitiationAuthorizer>(MockBehavior.Strict);
        authorizer.Setup(a => a.AuthorizeAsync(actingUser, tenantId, "acme/web", "research", It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkflowInitiationDecision.Allow());
        var elsa = new Mock<IElsaWorkflowService>(MockBehavior.Strict);
        elsa.Setup(e => e.StartWorkflowAsync("research", It.IsAny<Dictionary<string, object>>()))
            .Callback<string, Dictionary<string, object>>((_, inp) => capturedInput = inp)
            .ReturnsAsync("wf-inst-7");
        var events = new Mock<IEventRepository>(MockBehavior.Strict);
        events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>()))
            .Callback<DomainEvent>(evt => appended.Add(evt))
            .ReturnsAsync((DomainEvent evt) => evt);

        var svc = new ChatWorkflowInitiationService(authorizer.Object, elsa.Object, events.Object);
        var res = await svc.InitiateAsync(new ChatWorkflowInitiationRequest(
            TenantId: tenantId,
            UserId: actingUser,
            WorkflowName: "research",
            RepoFullName: "acme/web",
            ConversationId: Guid.NewGuid(),
            TurnId: Guid.NewGuid(),
            Input: new Dictionary<string, object>
            {
                ["acceptanceRulesJson"] = """{"autonomyLevel":100,"acceptorRequirement":"any"}""",
                ["AcceptanceRulesJSON"] = """{"autonomyLevel":100}""",
                ["issueNumber"] = 42,
            },
            IssueId: "acme/web#42"));

        res.Allowed.Should().BeTrue();
        capturedInput.Should().NotBeNull();
        capturedInput!.Keys.Should().NotContain(k => k.Equals("acceptanceRulesJson", StringComparison.OrdinalIgnoreCase));
        capturedInput["issueNumber"].Should().Be(42);

        using var data = JsonDocument.Parse(appended.Single(e => e.Type == ChatEvents.WorkflowInitiated).Data);
        data.RootElement.GetProperty("droppedInputKeys").EnumerateArray().Select(e => e.GetString())
            .Should().BeEquivalentTo("acceptanceRulesJson", "AcceptanceRulesJSON");
    }

    [Test]
    public async Task Unauthorized_initiation_does_not_dispatch_and_emits_WORKFLOW_REFUSED()
    {
        var tenantId = Guid.NewGuid();
        var actingUser = Guid.NewGuid();
        var convId = Guid.NewGuid();
        var turnId = Guid.NewGuid();
        var appended = new List<DomainEvent>();

        var authorizer = new Mock<IWorkflowInitiationAuthorizer>(MockBehavior.Strict);
        authorizer.Setup(a => a.AuthorizeAsync(actingUser, tenantId, "acme/private", "single-issue-cycle", It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkflowInitiationDecision.Deny("user lacks contribute access on acme/private"));

        var elsa = new Mock<IElsaWorkflowService>(MockBehavior.Strict);
        var events = new Mock<IEventRepository>(MockBehavior.Strict);
        events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>()))
            .Callback<DomainEvent>(evt => appended.Add(evt))
            .ReturnsAsync((DomainEvent evt) => evt);

        var svc = new ChatWorkflowInitiationService(authorizer.Object, elsa.Object, events.Object);
        var res = await svc.InitiateAsync(new ChatWorkflowInitiationRequest(
            TenantId: tenantId,
            UserId: actingUser,
            WorkflowName: "single-issue-cycle",
            RepoFullName: "acme/private",
            ConversationId: convId,
            TurnId: turnId));

        res.Allowed.Should().BeFalse();
        res.RefusalReason.Should().Contain("contribute");
        elsa.VerifyNoOtherCalls();

        appended.Should().ContainSingle(e => e.Type == ChatEvents.WorkflowRefused);
        appended.Single().Data.Should().Contain("acme/private");
    }

    [Test]
    public async Task WorkflowControlTool_chat_dispatch_routes_through_ChatWorkflowInitiationService_and_fails_closed_if_unwired()
    {
        var tenantId = Guid.NewGuid();
        var actingUser = Guid.NewGuid();
        var convId = Guid.NewGuid();
        var ctx = new OrchestratorToolContext(
            TenantId: tenantId,
            UserId: null,
            ActingUserId: actingUser,
            DecisionSessionId: null,
            CorrelationId: $"chat:{convId:D}",
            AllowWriteVerbs: true);

        var elsa = new Mock<IElsaWorkflowService>(MockBehavior.Strict);

        // Unwired -> fail closed, never touch Elsa directly.
        var unwiredTool = new WorkflowControlTool(ctx, elsa.Object);
        var unwiredRes = await unwiredTool.ExecuteAsync(
            "c1", """{"verb":"dispatch","workflowName":"single-issue-cycle","repo":"acme/web"}""");
        unwiredRes.Success.Should().BeFalse();
        unwiredRes.Output.Should().Contain("not configured");
        elsa.VerifyNoOtherCalls();

        // Wired -> routes through IChatWorkflowInitiationService.
        var init = new Mock<IChatWorkflowInitiationService>(MockBehavior.Strict);
        init.Setup(i => i.InitiateAsync(
                It.Is<ChatWorkflowInitiationRequest>(r =>
                    r.UserId == actingUser &&
                    r.TenantId == tenantId &&
                    r.ConversationId == convId &&
                    r.WorkflowName == "single-issue-cycle" &&
                    r.RepoFullName == "acme/web"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(ChatWorkflowInitiationResult.Initiated("wf-42"));

        var wiredTool = new WorkflowControlTool(ctx, elsa.Object, init.Object);
        var wiredRes = await wiredTool.ExecuteAsync(
            "c2", """{"verb":"dispatch","workflowName":"single-issue-cycle","repo":"acme/web","input":{"initiatedBy":"spoofed"}}""");
        wiredRes.Success.Should().BeTrue();
        wiredRes.Output.Should().Contain("wf-42");
        wiredRes.Output.Should().Contain(actingUser.ToString("D"));
        elsa.VerifyNoOtherCalls();
    }

    // ── the registry: what a model may start, and with which inputs ────────────

    [Test]
    public async Task Chat_initiation_refuses_a_workflow_not_in_the_registry_before_any_check()
    {
        var tenantId = Guid.NewGuid();
        var actingUser = Guid.NewGuid();
        var appended = new List<DomainEvent>();
        var authorizer = new Mock<IWorkflowInitiationAuthorizer>(MockBehavior.Strict);
        var elsa = new Mock<IElsaWorkflowService>(MockBehavior.Strict);
        var events = new Mock<IEventRepository>(MockBehavior.Strict);
        events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>()))
            .Callback<DomainEvent>(evt => appended.Add(evt))
            .ReturnsAsync((DomainEvent evt) => evt);

        var svc = new ChatWorkflowInitiationService(authorizer.Object, elsa.Object, events.Object);
        var res = await svc.InitiateAsync(new ChatWorkflowInitiationRequest(
            TenantId: tenantId, UserId: actingUser, WorkflowName: "document-lifecycle",
            RepoFullName: "acme/web", ConversationId: Guid.NewGuid(), TurnId: Guid.NewGuid()));

        res.Allowed.Should().BeFalse();
        res.RefusalReason.Should().Contain("can't be started from chat");
        authorizer.VerifyNoOtherCalls();
        elsa.VerifyNoOtherCalls();
        appended.Should().ContainSingle(e => e.Type == ChatEvents.WorkflowRefused);
    }

    [Test]
    public async Task Chat_initiation_keeps_only_the_registry_inputs_and_records_the_rest()
    {
        var tenantId = Guid.NewGuid();
        var actingUser = Guid.NewGuid();
        Dictionary<string, object>? captured = null;
        var appended = new List<DomainEvent>();
        var authorizer = new Mock<IWorkflowInitiationAuthorizer>(MockBehavior.Strict);
        authorizer.Setup(a => a.AuthorizeAsync(actingUser, tenantId, "acme/web", "single-issue-cycle", It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkflowInitiationDecision.Allow());
        var elsa = new Mock<IElsaWorkflowService>(MockBehavior.Strict);
        elsa.Setup(e => e.StartWorkflowAsync("single-issue-cycle", It.IsAny<Dictionary<string, object>>()))
            .Callback<string, Dictionary<string, object>>((_, inp) => captured = inp)
            .ReturnsAsync("wf-1");
        var events = new Mock<IEventRepository>(MockBehavior.Strict);
        events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>()))
            .Callback<DomainEvent>(evt => appended.Add(evt))
            .ReturnsAsync((DomainEvent evt) => evt);

        var svc = new ChatWorkflowInitiationService(authorizer.Object, elsa.Object, events.Object);
        await svc.InitiateAsync(new ChatWorkflowInitiationRequest(
            TenantId: tenantId, UserId: actingUser, WorkflowName: "single-issue-cycle",
            RepoFullName: "acme/web", ConversationId: Guid.NewGuid(), TurnId: Guid.NewGuid(),
            Input: new Dictionary<string, object>
            {
                ["issueNumber"] = 42,
                ["requireProdApproval"] = false,
                ["repository"] = "acme/other",
            }));

        captured!["issueNumber"].Should().Be(42);
        captured.Should().NotContainKey("requireProdApproval");
        captured["repository"].Should().Be("acme/web", "the authorized repository, never the model's");
        using var data = JsonDocument.Parse(appended.Single(e => e.Type == ChatEvents.WorkflowInitiated).Data);
        data.RootElement.GetProperty("droppedInputKeys").EnumerateArray().Select(e => e.GetString())
            .Should().BeEquivalentTo("requireProdApproval", "repository");
    }

    [Test]
    public async Task WorkflowControlTool_chat_dispatch_refuses_a_workflow_not_in_the_registry_plainly()
    {
        var ctx = new OrchestratorToolContext(
            TenantId: Guid.NewGuid(), UserId: null, ActingUserId: Guid.NewGuid(), DecisionSessionId: null,
            CorrelationId: $"chat:{Guid.NewGuid():D}", AllowWriteVerbs: true);
        var elsa = new Mock<IElsaWorkflowService>(MockBehavior.Strict);
        var init = new Mock<IChatWorkflowInitiationService>(MockBehavior.Strict);

        var tool = new WorkflowControlTool(ctx, elsa.Object, init.Object);
        var res = await tool.ExecuteAsync("c1",
            """{"verb":"dispatch","workflowName":"emergency-rollback","repo":"acme/web"}""");

        res.Success.Should().BeFalse();
        res.Output.Should().Contain("'emergency-rollback' can't be started from chat or by the orchestrator")
            .And.Contain("single-issue-cycle");
        init.VerifyNoOtherCalls();
        elsa.VerifyNoOtherCalls();
    }

    // The orchestrator's own acceptance and escalation turns run with no acting user and write verbs
    // on, so its dispatch skips the chat service. The tool applies the same registry to it: an injected
    // orchestrator can't dispatch a binding with rules saying anyone may accept, then accept it itself,
    // and it can name only a repository the tenant may use.
    private static OrchestratorToolContext OrchestratorCtx(Guid tenantId) => new(
        TenantId: tenantId, UserId: null, ActingUserId: null, DecisionSessionId: Guid.NewGuid(),
        CorrelationId: "acceptance:x", AllowWriteVerbs: true);

    [Test]
    public async Task WorkflowControlTool_orchestrator_dispatch_keeps_only_the_registry_inputs()
    {
        var tenantId = Guid.NewGuid();
        Dictionary<string, object>? captured = null;
        var elsa = new Mock<IElsaWorkflowService>(MockBehavior.Strict);
        elsa.Setup(e => e.StartWorkflowAsync("design-proposal", It.IsAny<Dictionary<string, object>>()))
            .Callback<string, Dictionary<string, object>>((_, inp) => captured = inp)
            .ReturnsAsync("wf-design");
        var repoAuth = new Mock<IGitRepoAuthorizer>(MockBehavior.Strict);
        repoAuth.Setup(a => a.AuthorizeAsync(tenantId, "acme/web", It.IsAny<CancellationToken>()))
            .ReturnsAsync(GitRepoAuthorization.Allow());

        var tool = new WorkflowControlTool(OrchestratorCtx(tenantId), elsa.Object, repoAuthorizer: repoAuth.Object);
        var res = await tool.ExecuteAsync("o1",
            """{"verb":"dispatch","workflowName":"design-proposal","repo":"acme/web","input":{"acceptanceRulesJson":"{\"acceptorRequirement\":\"any\",\"autonomyLevel\":100}","ACCEPTANCERULESJSON":"{}","documentType":"plan","reviewWorkflowDefinitionId":"x","tenantId":"other","requirement":"queue the export"}}""");

        res.Success.Should().BeTrue(res.Output);
        captured!.Keys.Should().BeEquivalentTo("requirement", "tenantId", "repository");
        captured["tenantId"].Should().Be(tenantId.ToString("D"));
        captured["repository"].Should().Be("acme/web");
        res.Output.Should().Contain("droppedInputKeys")
            .And.Contain("acceptanceRulesJson").And.Contain("ACCEPTANCERULESJSON")
            .And.Contain("documentType").And.Contain("reviewWorkflowDefinitionId");
    }

    [Test]
    public async Task WorkflowControlTool_orchestrator_dispatch_refuses_unregistered_workflows_and_foreign_repositories()
    {
        var tenantId = Guid.NewGuid();
        var elsa = new Mock<IElsaWorkflowService>(MockBehavior.Strict);
        var repoAuth = new Mock<IGitRepoAuthorizer>(MockBehavior.Strict);
        repoAuth.Setup(a => a.AuthorizeAsync(tenantId, "acme/secret", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitRepoAuthorization(false, "not this tenant's repository"));

        var tool = new WorkflowControlTool(OrchestratorCtx(tenantId), elsa.Object, repoAuthorizer: repoAuth.Object);

        var lifecycle = await tool.ExecuteAsync("o1",
            """{"verb":"dispatch","workflowName":"document-lifecycle","repo":"acme/web"}""");
        lifecycle.Success.Should().BeFalse();
        lifecycle.Output.Should().Contain("can't be started");

        var foreign = await tool.ExecuteAsync("o2",
            """{"verb":"dispatch","workflowName":"research","repo":"acme/secret"}""");
        foreign.Success.Should().BeFalse();
        foreign.Output.Should().Contain("not this tenant's repository");

        var noRepo = await tool.ExecuteAsync("o3", """{"verb":"dispatch","workflowName":"research"}""");
        noRepo.Success.Should().BeFalse();
        noRepo.Output.Should().Contain("repo is required");

        var unwired = new WorkflowControlTool(OrchestratorCtx(tenantId), elsa.Object);
        var unwiredRes = await unwired.ExecuteAsync("o4",
            """{"verb":"dispatch","workflowName":"research","repo":"acme/web"}""");
        unwiredRes.Success.Should().BeFalse();
        unwiredRes.Output.Should().Contain("not configured");

        elsa.VerifyNoOtherCalls();
    }
}
