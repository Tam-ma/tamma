using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Tamma.Activities.LlmCall.Credentials;
using Tamma.Activities.LlmCall.Tools;
using Tamma.Api.Services.Agents;
using Tamma.Api.Services.Orchestrator;
using Tamma.Api.Services.Providers;
using Tamma.Api.Services.Security;
using Tamma.Api.Tests.Infrastructure;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;
using Tamma.Core.Documents.Channels;
using Tamma.Data.Entities;

namespace Tamma.Api.Tests.Orchestrator;

/// <summary>A provider that fails, through the real turn runner and tool loop: only the HTTP answer is made up.</summary>
[TestFixture]
public class OrchestratorProviderFailureTests
{
    private const string Marker = "MARKER-9c1f";
    private CapturingLoggerProvider _log = null!;
    private ILoggerFactory _logs = null!;

    [SetUp]
    public void SetUp()
    {
        _log = new CapturingLoggerProvider();
        _logs = LoggerFactory.Create(b => b.AddProvider(_log).SetMinimumLevel(LogLevel.Trace));
    }

    [TearDown]
    public void TearDown()
    {
        _logs.Dispose();
        _log.Dispose();
    }

    private OrchestratorTestHarness.Rig Rig(Func<CancellationToken, Task<HttpResponseMessage>> answer)
    {
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(c => c.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new Answers(answer)));
        var loop = new InlineToolLoopRunner(
            _logs.CreateLogger<InlineToolLoopRunner>(), clients.Object, new ConfigurationBuilder().Build(), sanitizer: null,
            new CatalogDefaultToolLoopAutonomyGate());
        var gate = new Mock<ISaaSProviderGate>();
        gate.Setup(g => g.InspectAsync(It.IsAny<ProviderGateContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(ProviderGateDecision.Allow(null));
        var budget = new Mock<IBudgetGuard>();
        budget.Setup(b => b.IsWithinBudgetAsync(It.IsAny<Guid?>(), It.IsAny<decimal>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var keys = new Mock<IProviderCredentialResolver>();
        keys.Setup(k => k.ResolveAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ProviderCredential("k", default, null, null));
        return new OrchestratorTestHarness.Rig(turns: new ToolLoopTurnRunner(
            gate.Object, budget.Object, keys.Object, loop, Mock.Of<IProviderPricingService>(), _logs.CreateLogger<ToolLoopTurnRunner>()));
    }

    private static Func<CancellationToken, Task<HttpResponseMessage>> Says(int status, string body)
        => _ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

    private static Task<AgentConversationMessage> Chat(OrchestratorTestHarness.Rig rig, CancellationToken ct = default)
    {
        var user = Guid.NewGuid();
        return rig.Instance.HandleConversationAsync(user, new AgentConversationMessage(Guid.NewGuid(), user, "user->agent", "hello"), ct: ct);
    }

    private void SaysNothingOfTheProvidersText(OrchestratorTestHarness.Rig rig)
    {
        rig.EmittedEvents.Should().NotContain(e => (e.Data + e.Tags).Contains(Marker));
        _log.Entries.Should().NotContain(e => e.Message.Contains(Marker));
    }

    [TestCase(401, """{"error":{"type":"authentication_error","message":"invalid x-api-key MARKER-9c1f"}}""",
        "the AI provider did not accept its key. Ask an admin to check the provider's key.")]
    [TestCase(402, """{"error":{"type":"billing_error","message":"MARKER-9c1f"}}""",
        "the AI provider reported a billing problem. Ask an admin to check the account at the provider.")]
    [TestCase(400, """{"error":{"type":"invalid_request_error","message":"Your credit balance is too low MARKER-9c1f"}}""",
        "the usage limit at the AI provider is used up. Ask an admin to check the account at the provider.")]
    [TestCase(404, """{"error":{"type":"not_found_error","message":"model: MARKER-9c1f"}}""",
        "the AI provider refused the chosen model or the request. Ask an admin to check the Orchestrator's provider and model.")]
    [TestCase(529, """{"error":{"type":"overloaded_error","message":"MARKER-9c1f"}}""",
        "the AI provider answered with an error. Try again.")]
    public async Task AFailureThatLasts_SaysWhoCanFixIt(int status, string body, string said)
    {
        var rig = Rig(Says(status, body));

        (await Chat(rig)).Text.Should().Be("I can't answer right now: " + said);

        rig.EmittedEvents.Single(e => e.Type == OrchestratorEvents.DecisionMade).Data.Should().Contain("\"reason\":\"turn-failed\"");
        SaysNothingOfTheProvidersText(rig);
    }

    [TestCase("network", "the AI provider could not be reached. Try again.")]
    [TestCase("timeout", "the AI provider could not be reached. Try again.")]
    [TestCase("html", "the AI provider answered with an error. Try again.")]
    [TestCase("blank", "the AI provider gave an empty answer. Try again.")]
    public async Task AnAnswerThatNeverCame_OrCannotBeRead_StillGetsAReply(string kind, string said)
    {
        var rig = Rig(kind switch
        {
            "network" => _ => throw new HttpRequestException(Marker),
            "timeout" => _ => throw new TaskCanceledException(Marker),
            "html" => Says(200, "<html>MARKER-9c1f</html>"),
            _ => Says(200, """{"content":[{"type":"text","text":"  "}],"stop_reason":"end_turn","usage":{"input_tokens":1,"output_tokens":1}}"""),
        });

        (await Chat(rig)).Text.Should().Be("I can't answer right now: " + said);

        rig.EmittedEvents.Single(e => e.Type == OrchestratorEvents.DecisionMade).Data.Should().Contain("\"reason\":\"turn-failed\"");
        SaysNothingOfTheProvidersText(rig);
    }

    [Test]
    public async Task ARealCancellation_StillCancels()
    {
        using var stop = new CancellationTokenSource();
        var rig = Rig(async ct =>
        {
            await stop.CancelAsync();
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("not reached");
        });

        await FluentActions.Awaiting(() => Chat(rig, stop.Token)).Should().ThrowAsync<OperationCanceledException>();

        rig.EmittedEvents.Should().NotContain(e => e.Type == OrchestratorEvents.DecisionMade);
    }

    private const string Accept = """{"routing":"decide-self","decision":{"kind":"accept"},"reasoningSummary":"x"}""";
    private const string Assign = """{"routing":"assign-to-role","roleWire":"admin","basis":"initiator","reasoningSummary":"x"}""";
    private const string Resolve = """{"routing":"disposition","disposition":"resolved","reasoningSummary":"x"}""";
    private static readonly EscalationRaised Escalation = new("esc-1", "escalated", "[]", "org/repo#42", "findings@v2");

    private static Task<HttpResponseMessage> Fail(string kind) => kind switch
    {
        "network" => throw new HttpRequestException(Marker),
        "blank" => Reply(" "),
        _ => Says(int.Parse(kind), """{"error":{"message":"MARKER-9c1f"}}""")(default),
    };

    private static Task<HttpResponseMessage> Reply(string text) => Says(200, System.Text.Json.JsonSerializer.Serialize(new
    {
        content = new[] { new { type = "text", text } }, stop_reason = "end_turn", usage = new { input_tokens = 1, output_tokens = 1 },
    }))(default);

    /// <summary>Each call of the model takes the next answer.</summary>
    private OrchestratorTestHarness.Rig RigWith(params Func<Task<HttpResponseMessage>>[] answers)
    {
        var next = new Queue<Func<Task<HttpResponseMessage>>>(answers);
        var rig = Rig(_ => next.Dequeue()());
        rig.Events.Setup(e => e.QueryAsync(It.IsAny<Guid?>(), "ESCALATION.TRIGGERED", null, It.IsAny<int>()))
            .ReturnsAsync([new DomainEvent { Type = "ESCALATION.TRIGGERED", Tags = """{"escalationId":"esc-1"}""", CreatedAt = DateTime.UtcNow }]);
        rig.Events.Setup(e => e.QueryAsync(It.IsAny<Guid?>(), "ESCALATION.RESOLVED", null, It.IsAny<int>())).ReturnsAsync([]);
        return rig;
    }

    private static Task HandleAsync(OrchestratorTestHarness.Rig rig, bool escalation, Guid id) => escalation
        ? rig.Instance.HandleEscalationAsync(Escalation, id)
        : rig.Instance.HandleAcceptanceRequestAsync(OrchestratorTestHarness.MakeRequest(), id);

    private static void NothingIsDecided(OrchestratorTestHarness.Rig rig)
    {
        rig.ResumeCalls.Should().BeEmpty();
        rig.EmittedEvents.Should().NotContain(e => e.Type == OrchestratorEvents.DecisionMade || e.Type == "ESCALATION.RESOLVED");
    }

    private static void NobodyIsAsked(OrchestratorTestHarness.Rig rig, Times times) => rig.TaskAssignment.Verify(t => t.AssignAsync(
        It.IsAny<Guid>(), It.IsAny<Tamma.Api.Services.Access.TaskRef>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
        It.IsAny<CancellationToken>()), times);

    [Test]
    public async Task AFailureThatMayPass_DecidesNothing_AndTheNextAttemptDecides(
        [Values("network", "500", "529", "429", "blank")] string kind, [Values] bool escalation)
    {
        var rig = RigWith(() => Fail(kind), () => Reply(escalation ? Resolve : Accept));
        var id = Guid.NewGuid();
        var before = rig.Instance.Session.Snapshot().Count(m => m.Role != "system");

        (await FluentActions.Awaiting(() => HandleAsync(rig, escalation, id)).Should().ThrowAsync<Tamma.Core.TammaError>())
            .Which.Retryable.Should().BeTrue();

        NothingIsDecided(rig);
        NobodyIsAsked(rig, Times.Never());
        rig.Inbox.Decided.Should().BeEmpty();
        rig.Instance.Session.Snapshot().Count(m => m.Role != "system").Should().Be(before);
        SaysNothingOfTheProvidersText(rig);

        await HandleAsync(rig, escalation, id);

        rig.Inbox.Decided[id].Kind.Should().Be(escalation ? "resolved" : "accept");
        rig.EmittedEvents.Single(e => e.Type == OrchestratorEvents.DecisionMade).Data.Should().Contain("\"reason\":\"model-decision\"");
        NobodyIsAsked(rig, Times.Never());
    }

    [Test]
    public async Task TheInbox_DeliversItAgain([Values] bool escalation)
    {
        var rig = RigWith(() => Fail("529"), () => Reply(escalation ? Resolve : Accept));
        var id = Guid.NewGuid();
        await rig.Inbox.EnqueueAsync(new OrchestratorInboxItem(
            id, rig.TenantId, escalation ? Escalation : new AcceptanceRequested(OrchestratorTestHarness.MakeRequest()), DateTimeOffset.UtcNow));
        using var stop = new CancellationTokenSource();
        var loop = rig.Instance.RunAsync(stop.Token);

        for (var i = 0; i < 100 && !(rig.Inbox.Decided.TryGetValue(id, out var saved) && saved.Applied); i++) await Task.Delay(50);
        await stop.CancelAsync();
        try { await loop; } catch (OperationCanceledException) { }

        rig.Inbox.Decided[id].Applied.Should().BeTrue();
        (await rig.Inbox.GetTenantsWithPendingItemsAsync()).Should().NotContain(rig.TenantId);
        rig.EmittedEvents.Should().ContainSingle(e => e.Type == OrchestratorEvents.DecisionMade);
    }

    [TestCase("network")]
    [TestCase("529")]
    public async Task AfterARefusedAssignment_AFailureThatMayPass_DecidesNothingEither(string kind)
    {
        var rig = RigWith(() => Reply(Assign), () => Fail(kind), () => Reply(Accept));
        rig.TaskAssignment.Setup(t => t.AssignAsync(It.IsAny<Guid>(), It.IsAny<Tamma.Api.Services.Access.TaskRef>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AssignmentResult.Refused(AssignmentOutcome.RefusedEmptyAudience, "nobody"));
        var id = Guid.NewGuid();
        var before = rig.Instance.Session.Snapshot();

        await FluentActions.Awaiting(() => HandleAsync(rig, escalation: false, id)).Should().ThrowAsync<Tamma.Core.TammaError>();

        NothingIsDecided(rig);
        NobodyIsAsked(rig, Times.Once());
        rig.Instance.Session.Snapshot().Should().Equal(before);

        await HandleAsync(rig, escalation: false, id);

        rig.Inbox.Decided[id].Kind.Should().Be("accept");
        rig.ResumeCalls.Should().ContainSingle();
    }

    [TestCase("401", "the AI provider did not accept its key (PROVIDER_KEY_REFUSED)")]
    [TestCase("400", "the AI provider answered with an error (PROVIDER_REQUEST_FAILED)")]
    public async Task AFailureThatLasts_GoesToAPerson(string kind, string why)
    {
        var acceptance = RigWith(() => Fail(kind));
        var result = await acceptance.Instance.HandleAcceptanceRequestAsync(OrchestratorTestHarness.MakeRequest());

        result.Decision.Should().BeOfType<AcceptanceDecision.Escalate>().Which.Detail
            .Should().Be($"The Orchestrator could not decide: {why}. A person must decide.");
        acceptance.ResumeCalls.Should().ContainSingle();
        SaysNothingOfTheProvidersText(acceptance);

        var escalation = RigWith(() => Fail(kind));
        (await escalation.Instance.HandleEscalationAsync(Escalation)).AssignedRole.Should().Be("admin");
        escalation.EmittedEvents.Should().NotContain(e => e.Type == "ESCALATION.RESOLVED");
        SaysNothingOfTheProvidersText(escalation);
    }

    [Test]
    public async Task ATurnOutOfSteps_GoesToAPerson_AndIsNotTriedForEver()
    {
        var rig = Rig(Says(200, """{"content":[{"type":"tool_use","id":"t1","name":"no_such_tool","input":{}}],"stop_reason":"tool_use","usage":{"input_tokens":1,"output_tokens":1}}"""));

        var result = await rig.Instance.HandleAcceptanceRequestAsync(OrchestratorTestHarness.MakeRequest());

        result.Decision.Should().BeOfType<AcceptanceDecision.Escalate>().Which.Detail.Should().Contain("(LOOP_EXHAUSTED)");
    }

    private sealed class Answers(Func<CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => answer(cancellationToken);
    }
}
