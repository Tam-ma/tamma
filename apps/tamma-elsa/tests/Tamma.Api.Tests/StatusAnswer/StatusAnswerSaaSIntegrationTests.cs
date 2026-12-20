using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Tamma.Api.Hubs;
using Tamma.Api.Services;
using Tamma.Api.Services.AcceptanceRules;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Channels;
using Tamma.Api.Services.Chat;
using Tamma.Api.Services.Documents;
using Tamma.Api.Services.Orchestrator;
using Tamma.Api.Services.Orchestrator.Tools;
using Tamma.Api.Services.StatusAnswer;
using Tamma.Core.Documents.Channels;
using Tamma.Core.StatusAnswer;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Tamma.Platforms.Abstractions;
using Tamma.Platforms.Abstractions.Models;

namespace Tamma.Api.Tests.StatusAnswer;

/// <summary>
/// Story D15-26 Part A — end-to-end SaaS tests covering:
/// <list type="number">
///   <item>Flow-selection routing over SaaS WebSocket chat (<see cref="UserChannelHub"/> → <see cref="OrchestratorChatService"/> → <see cref="StatusAnswerService"/>):
///     status-shaped questions route to <c>status-answer</c>, NEVER a direct orchestrator memory reply.</item>
///   <item>Computed claim-source done check: passes when sourced; loops back to <c>gather</c> when unsourced.</item>
///   <item>Reconcile precedence + <c>fix-stale</c>: live decision board (<c>decided</c>) beats stale PR body (<c>awaiting approval</c>) and updates/flags PR body.</item>
///   <item>Per-user repository access attenuation during read-only <c>gather</c>.</item>
/// </list>
/// </summary>
[TestFixture]
public sealed class StatusAnswerSaaSIntegrationTests
{
    [Test]
    public async Task ComputedClaimCheck_LoopsBackToGather_WhenAttempt1HasUnsourcedClaim_ThenPassesOnAttempt2()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var convId = Guid.NewGuid();
        var emitted = new List<DomainEvent>();

        var events = new Mock<IEventRepository>();
        events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>()))
            .Callback<DomainEvent>(emitted.Add)
            .ReturnsAsync((DomainEvent e) => e);

        var gatherAttempts = new List<int>();
        var gatherer = new Mock<IStatusAnswerSourceGatherer>();
        gatherer.Setup(g => g.GatherAsync(
                It.IsAny<Guid>(),
                It.IsAny<StatusAnswerRequest>(),
                It.IsAny<StatusClassification>(),
                It.IsAny<IReadOnlyCollection<StatusSourceKind>?>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid runId, StatusAnswerRequest _, StatusClassification _, IReadOnlyCollection<StatusSourceKind>? _, int attempt, CancellationToken _) =>
            {
                gatherAttempts.Add(attempt);
                if (attempt == 1)
                {
                    // Attempt 1 didn't yet gather the decision board source.
                    return (
                        (IReadOnlyList<StatusSourceRecord>)Array.Empty<StatusSourceRecord>(),
                        (IReadOnlyList<StatusSourceKind>)new[] { StatusSourceKind.EventStore });
                }

                // Attempt 2 reads the live decision board in this run.
                var liveDecision = new StatusSourceRecord(
                    SourceId: "decision:lawh-D-1",
                    Kind: StatusSourceKind.DecisionBoard,
                    Title: "Decision D-1",
                    Link: "https://lawh.tamma.dev/decisions/D-1",
                    SubjectKey: "decision:D-1",
                    State: "decided",
                    Summary: "Owner approved Option A",
                    ObservedAt: DateTimeOffset.UtcNow,
                    ReadInRunId: runId);

                return (
                    (IReadOnlyList<StatusSourceRecord>)new[] { liveDecision },
                    (IReadOnlyList<StatusSourceKind>)new[] { StatusSourceKind.EventStore, StatusSourceKind.DecisionBoard });
            });

        // Composer emits an unsourced claim on attempt 1 (triggers retry loop), then properly sourced on attempt 2.
        var composer = new Mock<IStatusAnswerComposer>();
        composer.Setup(c => c.ComposeAsync(
                It.IsAny<Guid>(),
                It.IsAny<StatusClassification>(),
                It.IsAny<ReconcileResult>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid runId, StatusClassification classification, ReconcileResult reconcile, int attempt, CancellationToken _) =>
            {
                if (attempt == 1)
                {
                    return new StatusAnswerDraft(
                        RunId: runId,
                        Claims: new[]
                        {
                            new StatusClaim("waiting", "Decision D-1 is waiting on approval", SourceId: "memory:stale-guess", SourceLink: "https://example.invalid"),
                        },
                        RenderedReply: "Decision D-1 is waiting on approval.");
                }

                return StatusAnswerFormatter.BuildDraft(runId, classification, reconcile);
            });

        var fixer = new StatusAnswerStaleFixer(NullLogger<StatusAnswerStaleFixer>.Instance);
        var service = new StatusAnswerService(
            gatherer.Object, fixer, events.Object, NullLogger<StatusAnswerService>.Instance, composer.Object);

        var request = new StatusAnswerRequest(
            TenantId: tenantId,
            ActingUserId: userId,
            ConversationId: convId,
            Question: "Did we decide D-1?");
        var result = await service.AnswerAsync(request);

        emitted.Should().BeEmpty("the engine writes no audit event before the reply is ready");
        result.Timing.Should().NotBeNull();
        result.Log!.Select(e => e.Type).Should().Equal(
            StatusAnswerEvents.Started,
            StatusAnswerEvents.Gathered,
            StatusAnswerEvents.ClaimCheckFailed,
            StatusAnswerEvents.Gathered,
            StatusAnswerEvents.ClaimCheckPassed,
            StatusAnswerEvents.Completed);
        result.Log!.Last().Data.Should().ContainKey("engineMs").And.ContainKey("stepWorkMs");
        await service.RecordAsync(request, result);
        emitted.Select(e => e.Id).Should().Equal(result.Log!.Select(e => e.Id), "each saved event keeps the id taken when its step ran");

        gatherAttempts.Should().Equal(1, 2);
        result.GatherAttempts.Should().Be(2);
        result.ClaimCheck.Passed.Should().BeTrue();
        result.Answer.RenderedReply.Should().Contain("decided");
        result.Answer.RenderedReply.Should().Contain("https://lawh.tamma.dev/decisions/D-1");

        emitted.Select(e => e.Type).Should().ContainInOrder(
            StatusAnswerEvents.Started,
            StatusAnswerEvents.Gathered,
            StatusAnswerEvents.ClaimCheckFailed,
            StatusAnswerEvents.Gathered,
            StatusAnswerEvents.ClaimCheckPassed,
            StatusAnswerEvents.Completed);
    }

    [Test]
    public async Task LiveDecisionBoard_BeatsStalePrBody_AndFixStaleUpdatesPrBody()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var convId = Guid.NewGuid();
        var emitted = new List<DomainEvent>();

        var events = new Mock<IEventRepository>();
        events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>()))
            .Callback<DomainEvent>(emitted.Add)
            .ReturnsAsync((DomainEvent e) => e);
        events.Setup(e => e.QueryEventsAsync(
                tenantId, It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<DateTimeOffset?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<bool>()))
            .ReturnsAsync((Array.Empty<DomainEvent>(), (int?)0));
        events.Setup(e => e.QueryAsync(tenantId, It.IsAny<string?>(), null, It.IsAny<int>()))
            .ReturnsAsync(new List<DomainEvent>());

        var pr42 = new PullRequest(
            Number: "42",
            Title: "Epic D15 plans",
            Body: "Status: awaiting approval — waiting on your answers.",
            SourceBranch: "feat/plans",
            TargetBranch: "main",
            State: PullRequestState.Open,
            IsDraft: false,
            HtmlUrl: "https://github.com/acme/shop/pull/42",
            AuthorLogin: "tamma-bot",
            CreatedAt: DateTimeOffset.UtcNow.AddHours(-3),
            UpdatedAt: DateTimeOffset.UtcNow.AddHours(-1));

        UpdatePullRequestRequest? capturedPrUpdate = null;
        var gitClient = new Mock<IGitPlatformClient>();
        gitClient.Setup(c => c.GetPullRequestAsync("acme", "shop", "42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<PullRequest>.FromOk(pr42));
        gitClient.Setup(c => c.UpdatePullRequestAsync(It.IsAny<UpdatePullRequestRequest>(), It.IsAny<CancellationToken>()))
            .Callback<UpdatePullRequestRequest, CancellationToken>((req, _) => capturedPrUpdate = req)
            .ReturnsAsync((UpdatePullRequestRequest req, CancellationToken _) =>
                PlatformResult<PullRequest>.FromOk(pr42 with { Body = req.Body }));

        var driver = new Mock<IGitPlatformDriver>();
        driver.SetupGet(d => d.Client).Returns(gitClient.Object);

        var platforms = new Mock<IPlatformResolver>();
        platforms.Setup(p => p.ResolveForTenantAsync(tenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(driver.Object);

        var repoAccess = new Mock<IRepoAccessEvaluator>();
        repoAccess.Setup(r => r.GetEffectiveAccessLevelAsync(userId, tenantId, null, "acme/shop", It.IsAny<CancellationToken>()))
            .ReturnsAsync("contribute");

        var decisionBoard = new Mock<IDecisionBoardReader>();
        decisionBoard.Setup(d => d.ReadLiveDecisionsAsync(
                It.IsAny<Guid>(), tenantId, userId, It.IsAny<StatusClassification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid runId, Guid _, Guid _, StatusClassification _, CancellationToken _) => new[]
            {
                new StatusSourceRecord(
                    SourceId: "decision:lawh-pr42",
                    Kind: StatusSourceKind.DecisionBoard,
                    Title: "Lawh decision board (PR #42 plans)",
                    Link: "https://lawh.tamma.dev/tamma/pr-42",
                    SubjectKey: "pr:acme/shop#42",
                    State: "decided",
                    Summary: "Owner decided: approved all plans",
                    ObservedAt: DateTimeOffset.UtcNow.AddMinutes(-5),
                    ReadInRunId: runId,
                    Repository: "acme/shop",
                    PullRequestNumber: 42),
            });

        var docs = new Mock<IDocumentInstanceRepository>();
        var elsa = new Mock<IElsaWorkflowService>();

        var gatherer = new LiveStatusAnswerSourceGatherer(
            events.Object,
            elsa.Object,
            docs.Object,
            platforms.Object,
            NullLogger<LiveStatusAnswerSourceGatherer>.Instance,
            repoAccess: repoAccess.Object,
            decisionBoard: decisionBoard.Object);

        var fixer = new StatusAnswerStaleFixer(
            NullLogger<StatusAnswerStaleFixer>.Instance,
            platforms.Object,
            repoAccess.Object);

        var service = new StatusAnswerService(
            gatherer, fixer, events.Object, NullLogger<StatusAnswerService>.Instance);

        var request = new StatusAnswerRequest(
            TenantId: tenantId,
            ActingUserId: userId,
            ConversationId: convId,
            Question: "Is acme/shop PR #42 done or waiting on me?");
        var result = await service.AnswerAsync(request);
        await service.RecordAsync(request, result);

        result.ClaimCheck.Passed.Should().BeTrue();
        result.Reconciliation.Facts.Should().Contain(f =>
            f.SubjectKey == "pr:acme/shop#42" && f.WinningSource.State == "decided");

        result.Reconciliation.StaleArtifacts.Should().ContainSingle(a =>
            a.ArtifactSourceId == "pr-body:acme/shop#42"
            && a.AuthoritativeState == "decided");

        result.StaleFixes.Should().ContainSingle(f => f.ActionTaken == "updated_pr_body");
        capturedPrUpdate.Should().NotBeNull();
        capturedPrUpdate!.Body.Should().Contain("Status update (live source):** `decided`");
        capturedPrUpdate.Body.Should().Contain("https://lawh.tamma.dev/tamma/pr-42");

        result.Answer.RenderedReply.Should().Contain("**Done**");
        result.Answer.RenderedReply.Should().Contain("https://lawh.tamma.dev/tamma/pr-42");
        result.Answer.RenderedReply.Should().Contain("**Stale docs / PR bodies flagged**");
        result.Answer.RenderedReply.Should().Contain("updated_pr_body");

        emitted.Select(e => e.Type).Should().Contain(StatusAnswerEvents.StaleFlagged);
        emitted.Select(e => e.Type).Should().Contain(StatusAnswerEvents.StaleFixed);
    }

    [Test]
    public async Task SaaSWebSocketChat_UserChannelHub_RoutesStatusQuestionsToStatusAnswer_NeverDirectMemoryReply()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var convId = Guid.NewGuid();
        var callOrder = new List<string>();
        var pushedEnvelopes = new List<(Guid TenantId, Guid UserId, ChannelEnvelope Envelope)>();

        var events = new Mock<IEventRepository>();
        events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>()))
            .Callback(() => callOrder.Add("audit-event"))
            .ReturnsAsync((DomainEvent evt) => evt);

        // Strict LLM turn runner: MUST NOT BE CALLED for status-shaped questions!
        var turnRunner = new Mock<IOrchestratorTurnRunner>(MockBehavior.Strict);

        var configService = new Mock<IOrchestratorConfigService>();
        var elsa = new Mock<IElsaWorkflowService>();
        var docs = new Mock<IDocumentInstanceRepository>();
        var platforms = new Mock<IPlatformResolver>();
        var rulesRepo = new Mock<IAcceptanceRulesRepository>();
        var rulesFactory = new GetAcceptanceRulesToolFactory(
            new AcceptanceRulesService(rulesRepo.Object, new AcceptanceRulesEventsService(events.Object)));
        var taskAssignment = new Mock<ITaskAssignmentService>();
        var inbox = new InMemoryOrchestratorInbox();

        var toolDeps = new OrchestratorToolDependencies(
            events.Object, elsa.Object, docs.Object, platforms.Object, rulesFactory);

        var instance = new OrchestratorAgentInstance(
            tenantId,
            ownerUserId: null,
            inbox,
            turnRunner.Object,
            configService.Object,
            toolDeps,
            new DocumentDecisionSubmissionService(elsa.Object),
            new EscalationDispositionService(events.Object, NullLogger<EscalationDispositionService>.Instance),
            taskAssignment.Object,
            events.Object,
            NullLogger<OrchestratorAgentInstance>.Instance);

        var agents = new Mock<IOrchestratorAgentRegistry>();
        OrchestratorAgentInstance? outInstance = instance;
        agents.Setup(a => a.TryGet(tenantId, out outInstance)).Returns(true);

        var recorder = new Mock<IChatTranscriptRecorder>();
        recorder.Setup(r => r.RecordReceivedAsync(tenantId, userId, It.IsAny<AgentConversationMessage>(), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("record-received"))
            .Returns(Task.CompletedTask);
        recorder.Setup(r => r.RecordSentAsync(tenantId, userId, It.IsAny<AgentConversationMessage>(), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("record-sent"))
            .Returns(Task.CompletedTask);

        var sender = new Mock<IUserChannelSender>();
        sender.Setup(s => s.SendToUserAsync(tenantId, userId, It.IsAny<ChannelEnvelope>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, Guid, ChannelEnvelope, CancellationToken>((t, u, env, _) =>
            {
                callOrder.Add("ws-channel-push");
                pushedEnvelopes.Add((t, u, env));
            })
            .Returns(Task.CompletedTask);

        var gatherer = new Mock<IStatusAnswerSourceGatherer>();
        gatherer.Setup(g => g.GatherAsync(
                It.IsAny<Guid>(), It.IsAny<StatusAnswerRequest>(), It.IsAny<StatusClassification>(),
                It.IsAny<IReadOnlyCollection<StatusSourceKind>?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid runId, StatusAnswerRequest _, StatusClassification _, IReadOnlyCollection<StatusSourceKind>? _, int _, CancellationToken _) =>
            {
                callOrder.Add("status-answer-gather");
                return (
                    (IReadOnlyList<StatusSourceRecord>)new[]
                    {
                        new StatusSourceRecord(
                            SourceId: "approval:sess-9",
                            Kind: StatusSourceKind.ApprovalHistory,
                            Title: "ADR-12 acceptance",
                            Link: "/api/tasks/sess-9",
                            SubjectKey: "approval:sess-9",
                            State: "awaiting_approval",
                            Summary: "Pending owner approval",
                            ObservedAt: DateTimeOffset.UtcNow,
                            ReadInRunId: runId,
                            WaitingOn: "owner"),
                    },
                    (IReadOnlyList<StatusSourceKind>)new[] { StatusSourceKind.ApprovalHistory });
            });

        var fixer = new StatusAnswerStaleFixer(NullLogger<StatusAnswerStaleFixer>.Instance);
        var statusAnswerService = new StatusAnswerService(
            gatherer.Object, fixer, events.Object, NullLogger<StatusAnswerService>.Instance);

        var chatService = new OrchestratorChatService(
            agents.Object,
            recorder.Object,
            sender.Object,
            Options.Create(new OrchestratorHostOptions { Enabled = true }),
            NullLogger<OrchestratorChatService>.Instance,
            statusAnswerService);

        // Drive through the real UserChannelHub.SendAgentMessage WebSocket hub method!
        var outbox = new Mock<IChannelOutboxRepository>();
        var hub = new UserChannelHub(outbox.Object, chatService, NullLogger<UserChannelHub>.Instance);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("tenantId", tenantId.ToString("D")),
            new Claim(ClaimTypes.NameIdentifier, userId.ToString("D")),
        }, "TestAuth"));
        var hubCtx = new Mock<HubCallerContext>();
        hubCtx.SetupGet(c => c.User).Returns(principal);
        hubCtx.SetupGet(c => c.ConnectionAborted).Returns(CancellationToken.None);
        hub.Context = hubCtx.Object;

        var relayResult = await hub.SendAgentMessage(
            new AgentConversationMessage(convId, Guid.NewGuid(), "user->agent", "What's waiting on me?"));

        relayResult.Accepted.Should().BeTrue();
        // The reply goes out before any status-answer audit event is written: zero engine writes
        // on the reply path. The events are saved right after the push.
        callOrder.Take(4).Should().Equal("record-received", "status-answer-gather", "record-sent", "ws-channel-push");
        callOrder.Skip(4).Should().NotBeEmpty().And.OnlyContain(c => c == "audit-event");
        turnRunner.VerifyNoOtherCalls(); // Direct orchestrator memory turn NEVER ran!

        pushedEnvelopes.Should().ContainSingle();
        var reply = pushedEnvelopes[0].Envelope.Message.Should().BeOfType<AgentConversationMessage>().Subject;
        reply.ConversationId.Should().Be(convId);
        reply.UserId.Should().Be(userId);
        reply.Direction.Should().Be("agent->user");
        reply.Text.Should().Contain("**Waiting**");
        reply.Text.Should().Contain("waiting on owner");
        reply.Text.Should().Contain("/api/tasks/sess-9");
    }

    [Test]
    public async Task LiveGatherer_EnforcesPerUserRepoAccessAttenuation_ForInaccessibleRepositories()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var runId = Guid.NewGuid();

        var events = new Mock<IEventRepository>();
        events.Setup(e => e.QueryEventsAsync(
                tenantId, It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<DateTimeOffset?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<bool>()))
            .ReturnsAsync((new[]
            {
                new DomainEvent
                {
                    Id = Guid.NewGuid(),
                    Type = "DECISION.RECORDED.SUCCESS",
                    TenantId = tenantId,
                    Tags = JsonSerializer.Serialize(new { repository = "acme/secret" }),
                    Data = JsonSerializer.Serialize(new { state = "decided", summary = "TOP SECRET" }),
                    CreatedAt = DateTime.UtcNow,
                    SequenceNumber = 1,
                },
            }, (int?)1));
        events.Setup(e => e.QueryAsync(tenantId, It.IsAny<string?>(), null, It.IsAny<int>()))
            .ReturnsAsync(new List<DomainEvent>());

        var repoAccess = new Mock<IRepoAccessEvaluator>();
        repoAccess.Setup(r => r.GetEffectiveAccessLevelAsync(userId, tenantId, null, "acme/secret", It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        var platforms = new Mock<IPlatformResolver>(MockBehavior.Strict);
        var elsa = new Mock<IElsaWorkflowService>();
        var docs = new Mock<IDocumentInstanceRepository>();

        var gatherer = new LiveStatusAnswerSourceGatherer(
            events.Object,
            elsa.Object,
            docs.Object,
            platforms.Object,
            NullLogger<LiveStatusAnswerSourceGatherer>.Instance,
            repoAccess: repoAccess.Object);

        var classification = StatusAnswerFlowSelector.Classify("Is acme/secret PR #9 done?");
        var (sources, _) = await gatherer.GatherAsync(
            runId,
            new StatusAnswerRequest(tenantId, userId, Guid.NewGuid(), "Is acme/secret PR #9 done?"),
            classification,
            additionalSources: null,
            attempt: 1);

        sources.Should().BeEmpty("user without read access to acme/secret must never see its events or PRs");
        platforms.VerifyNoOtherCalls();
    }
}
