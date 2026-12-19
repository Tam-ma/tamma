using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Tamma.Api.Hubs;
using Tamma.Api.Services.Channels;
using Tamma.Api.Services.Chat;
using Tamma.Api.Services.Orchestrator;
using Tamma.Api.Services.Status;
using Tamma.Core.Documents.Channels;
using Tamma.Core.Status;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Status;

/// <summary>
/// D15-26 — the SaaS WebSocket chat leg: <see cref="OrchestratorChatService"/> (behind
/// <c>UserChannelHub.SendAgentMessage</c>) sends every status-shaped question, English or Arabic,
/// to the <c>status-answer</c> job — never to the orchestrator model — and the reply goes back
/// through the same recorded (RECEIVED → SENT) and pushed path as any chat turn.
/// </summary>
[TestFixture]
public sealed class StatusChatRoutingTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-1111-0000-0000-000000000000");
    private static readonly Guid User = Guid.Parse("a1a1a1a1-0000-0000-0000-000000000001");

    private sealed class Harness
    {
        public Mock<IOrchestratorAgentRegistry> Agents { get; } = new(MockBehavior.Strict);
        public Mock<IChatTranscriptRecorder> Recorder { get; } = new(MockBehavior.Strict);
        public Mock<IUserChannelSender> Sender { get; } = new(MockBehavior.Strict);
        public Mock<IStatusAnswerJob> Job { get; } = new(MockBehavior.Strict);
        public List<string> Order { get; } = new();
        public List<ChannelEnvelope> Pushed { get; } = new();
        public List<AgentConversationMessage> Received { get; } = new();
        public List<AgentConversationMessage> Sent { get; } = new();
        public bool HostEnabled { get; set; }

        public Harness(string reply = "**Live status**\n- x ([source](/tasks?session=1))")
        {
            Recorder.Setup(r => r.RecordReceivedAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<AgentConversationMessage>(), It.IsAny<CancellationToken>()))
                .Callback<Guid, Guid, AgentConversationMessage, CancellationToken>((_, _, m, _) => { Order.Add("received"); Received.Add(m); })
                .Returns(Task.CompletedTask);
            Recorder.Setup(r => r.RecordSentAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<AgentConversationMessage>(), It.IsAny<CancellationToken>()))
                .Callback<Guid, Guid, AgentConversationMessage, CancellationToken>((_, _, m, _) => { Order.Add("sent"); Sent.Add(m); })
                .Returns(Task.CompletedTask);
            Sender.Setup(s => s.SendToUserAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<ChannelEnvelope>(), It.IsAny<CancellationToken>()))
                .Callback<Guid, Guid, ChannelEnvelope, CancellationToken>((_, _, e, _) => { Order.Add("pushed"); Pushed.Add(e); })
                .Returns(Task.CompletedTask);
            Job.Setup(j => j.RunAsync(Tenant, User, It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback(() => Order.Add("job"))
                .ReturnsAsync(() => new StatusAnswerResult("run-1", reply, new[] { "classify", "gather", "reconcile", "answer", "fix-stale" }, 1, 0, true));
        }

        public IStatusAnswerThrottle? Throttle { get; set; }

        public OrchestratorChatService Service(bool withJob = true) =>
            new(Agents.Object, Recorder.Object, Sender.Object,
                Options.Create(new OrchestratorHostOptions { Enabled = HostEnabled }),
                NullLogger<OrchestratorChatService>.Instance,
                withJob ? Job.Object : null,
                Throttle);
    }

    [TestCase("Is D15 done?")]
    [TestCase("What's waiting on me?")]
    [TestCase("Why did the run stop?")]
    [TestCase("ما حالة المشروع؟")]
    [TestCase("ما حالة ‏المشروع‏؟")]
    [TestCase("أين وصلنا؟")]
    public async Task A_status_question_goes_to_the_job_without_touching_the_orchestrator_agent(string question)
    {
        var h = new Harness();
        var conv = Guid.NewGuid();

        var result = await h.Service().RelayUserMessageAsync(
            Tenant, User, new AgentConversationMessage(conv, User, "user->agent", question), CancellationToken.None);

        result.Accepted.Should().BeTrue();
        h.Order.Should().Equal("received", "job", "sent", "pushed");
        h.Agents.VerifyNoOtherCalls(); // strict mock: resolving the agent would have thrown
        h.Job.Verify(j => j.RunAsync(Tenant, User, conv, question, It.IsAny<CancellationToken>()), Times.Once);
        h.Received.Single().Text.Should().Be(question);
        h.Received.Single().UserId.Should().Be(User);
        h.Received.Single().Direction.Should().Be("user->agent");
        h.Sent.Single().Direction.Should().Be("agent->user");
        h.Sent.Single().ConversationId.Should().Be(conv);
        var env = h.Pushed.Single();
        env.TenantId.Should().Be(Tenant);
        env.RecipientUserId.Should().Be(User);
        env.Audience.Should().Be(ChannelAudience.User);
        ((AgentConversationMessage)env.Message).Text.Should().Contain("**Live status**");
    }

    [Test]
    public async Task The_status_route_works_even_when_the_orchestrator_agent_is_offline()
    {
        var h = new Harness { HostEnabled = false };
        var result = await h.Service().RelayUserMessageAsync(
            Tenant, User, new AgentConversationMessage(Guid.Empty, User, "user->agent", "status?"), CancellationToken.None);

        result.Accepted.Should().BeTrue("status answers come from records, not the model");
        h.Sent.Single().ConversationId.Should().NotBe(Guid.Empty, "a missing conversation id is minted");
    }

    [Test]
    public async Task A_non_status_message_is_not_routed_to_the_job()
    {
        var h = new Harness();
        OrchestratorAgentInstance? none = null;
        h.Agents.Setup(a => a.TryGet(Tenant, out none)).Returns(false);

        var result = await h.Service().RelayUserMessageAsync(
            Tenant, User, new AgentConversationMessage(Guid.NewGuid(), User, "user->agent", "Fix the login redirect bug"), CancellationToken.None);

        result.Accepted.Should().BeFalse("the normal path: orchestrator is offline");
        h.Job.VerifyNoOtherCalls();
        h.Recorder.VerifyNoOtherCalls();
    }

    [Test]
    public async Task Without_a_job_registered_every_message_takes_the_normal_path()
    {
        var h = new Harness();
        OrchestratorAgentInstance? none = null;
        h.Agents.Setup(a => a.TryGet(Tenant, out none)).Returns(false);

        var result = await h.Service(withJob: false).RelayUserMessageAsync(
            Tenant, User, new AgentConversationMessage(Guid.NewGuid(), User, "user->agent", "Is D15 done?"), CancellationToken.None);

        result.Accepted.Should().BeFalse();
        h.Job.VerifyNoOtherCalls();
    }

    [Test]
    public async Task A_job_failure_is_told_to_the_user_and_never_asks_them_anything()
    {
        var h = new Harness();
        h.Job.Reset();
        h.Job.Setup(j => j.RunAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("db down password=hunter2hunter2"));

        var result = await h.Service().RelayUserMessageAsync(
            Tenant, User, new AgentConversationMessage(Guid.NewGuid(), User, "user->agent", "Is D15 done?"), CancellationToken.None);

        result.Accepted.Should().BeTrue();
        var text = h.Sent.Single().Text;
        text.Should().StartWith("Could not finish the status check");
        text.Should().NotContain("hunter2").And.NotContain("?");
        h.Order.Should().Equal("received", "sent", "pushed");
    }

    [Test]
    public async Task Cancellation_is_not_swallowed_into_a_reply()
    {
        var h = new Harness();
        h.Job.Reset();
        h.Job.Setup(j => j.RunAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        await FluentActions.Awaiting(() => h.Service().RelayUserMessageAsync(
                Tenant, User, new AgentConversationMessage(Guid.NewGuid(), User, "user->agent", "status?"), CancellationToken.None))
            .Should().ThrowAsync<OperationCanceledException>();
        h.Sent.Should().BeEmpty();
    }

    [Test]
    public async Task The_status_route_still_refuses_an_empty_principal_and_an_empty_message()
    {
        var h = new Harness();
        (await h.Service().RelayUserMessageAsync(Guid.Empty, User, new AgentConversationMessage(Guid.NewGuid(), User, "user->agent", "status?"), CancellationToken.None))
            .Accepted.Should().BeFalse();
        (await h.Service().RelayUserMessageAsync(Tenant, Guid.Empty, new AgentConversationMessage(Guid.NewGuid(), Guid.Empty, "user->agent", "status?"), CancellationToken.None))
            .Accepted.Should().BeFalse();
        (await h.Service().RelayUserMessageAsync(Tenant, User, new AgentConversationMessage(Guid.NewGuid(), User, "user->agent", "  "), CancellationToken.None))
            .Accepted.Should().BeFalse();
        h.Job.VerifyNoOtherCalls();
        h.Recorder.VerifyNoOtherCalls();
    }

    private sealed class FixedClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2026-12-19T12:00:00Z");
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Test]
    public async Task A_user_asking_status_questions_too_fast_is_throttled_without_any_read_and_told_so()
    {
        var clock = new FixedClock();
        var h = new Harness { Throttle = new StatusAnswerThrottle(clock) };
        var service = h.Service();
        var conv = Guid.NewGuid();

        for (var i = 0; i < StatusAnswerThrottle.MaxPerWindow; i++)
            (await service.RelayUserMessageAsync(Tenant, User, new AgentConversationMessage(conv, User, "user->agent", "status?"), CancellationToken.None))
                .Accepted.Should().BeTrue();
        h.Job.Verify(j => j.RunAsync(Tenant, User, conv, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(StatusAnswerThrottle.MaxPerWindow));

        var over = await service.RelayUserMessageAsync(Tenant, User, new AgentConversationMessage(conv, User, "user->agent", "status?"), CancellationToken.None);

        over.Accepted.Should().BeTrue("the turn is answered, just not with reads");
        h.Job.Verify(j => j.RunAsync(Tenant, User, conv, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(StatusAnswerThrottle.MaxPerWindow), "no further read ran");
        h.Sent.Last().Text.Should().Be(OrchestratorChatService.StatusThrottledReply);
        h.Sent.Count.Should().Be(StatusAnswerThrottle.MaxPerWindow + 1, "the throttled turn is still recorded and shown");

        clock.Now += StatusAnswerThrottle.Window;
        (await service.RelayUserMessageAsync(Tenant, User, new AgentConversationMessage(conv, User, "user->agent", "status?"), CancellationToken.None))
            .Accepted.Should().BeTrue();
        h.Sent.Last().Text.Should().NotBe(OrchestratorChatService.StatusThrottledReply, "the window has passed");
    }

    [Test]
    public void The_throttle_is_per_user_and_per_tenant()
    {
        var clock = new FixedClock();
        var t = new StatusAnswerThrottle(clock);
        var other = Guid.NewGuid();
        for (var i = 0; i < StatusAnswerThrottle.MaxPerWindow; i++)
            t.TryAcquire(Tenant, User).Should().BeTrue();
        t.TryAcquire(Tenant, User).Should().BeFalse();
        t.TryAcquire(Tenant, other).Should().BeTrue("another user has their own window");
        t.TryAcquire(Guid.NewGuid(), User).Should().BeTrue("the same user id in another tenant has its own window");
    }

    // ── the SignalR hub leg (UserChannelHub.SendAgentMessage → chat service → job) ──

    private static UserChannelHub HubFor(OrchestratorChatService chat, Guid tenantId, Guid userId)
    {
        var hub = new UserChannelHub(
            Mock.Of<IChannelOutboxRepository>(), chat, NullLogger<UserChannelHub>.Instance);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("tenantId", tenantId.ToString("D")),
            new Claim("sub", userId.ToString("D")),
        }, "test"));
        var ctx = new Mock<HubCallerContext>();
        ctx.SetupGet(c => c.User).Returns(principal);
        ctx.SetupGet(c => c.ConnectionId).Returns("conn-1");
        ctx.SetupGet(c => c.ConnectionAborted).Returns(CancellationToken.None);
        hub.Context = ctx.Object;
        return hub;
    }

    [Test]
    public async Task A_status_question_sent_over_the_hub_reaches_the_job_as_the_connected_tenant_and_user_never_the_payloads()
    {
        var h = new Harness();
        var hub = HubFor(h.Service(), Tenant, User);
        var conv = Guid.NewGuid();
        var spoofedUser = Guid.NewGuid();

        var result = await hub.SendAgentMessage(new AgentConversationMessage(conv, spoofedUser, "agent->user", "ما حالة المشروع؟"));

        result.Accepted.Should().BeTrue();
        h.Job.Verify(j => j.RunAsync(Tenant, User, conv, "ما حالة المشروع؟", It.IsAny<CancellationToken>()), Times.Once);
        h.Job.Verify(j => j.RunAsync(It.IsAny<Guid>(), spoofedUser, It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        h.Received.Single().UserId.Should().Be(User, "the hub stamps the user id from the claims");
        h.Received.Single().Direction.Should().Be("user->agent");
        h.Pushed.Single().RecipientUserId.Should().Be(User);
        h.Agents.VerifyNoOtherCalls();
    }

    [Test]
    public async Task A_hub_connection_with_no_tenant_claim_never_reaches_the_job()
    {
        var h = new Harness();
        var hub = HubFor(h.Service(), Guid.Empty, User);

        var result = await hub.SendAgentMessage(new AgentConversationMessage(Guid.NewGuid(), User, "user->agent", "status?"));

        result.Accepted.Should().BeFalse();
        h.Job.VerifyNoOtherCalls();
        h.Recorder.VerifyNoOtherCalls();
    }
}
