using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Tamma.Activities.LlmCall;
using Tamma.Activities.LlmCall.Credentials;
using Tamma.Activities.LlmCall.Models;
using Tamma.Activities.LlmCall.Tools;
using Tamma.Api.Services.Agents;
using Tamma.Api.Services.Providers;
using Tamma.Api.Services.Security;
using Tamma.Api.Tests.Infrastructure;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Agents;

/// <summary>
/// A provider's error body can repeat the prompt. These run the real loop and the real
/// <see cref="ManagedAgent"/> against a provider whose body holds a marker, and look for it in
/// every log, event, result and engine variable. Tamma asks providers for whole replies only, so
/// the streaming cases are a provider that answers with an event stream anyway.
/// </summary>
[TestFixture]
public class ProviderErrorBodyLeakTests
{
    private const string Marker = "MARKER-7f3a";
    private const string Json = "application/json";
    private const string Stream = "text/event-stream";

    private CapturingLoggerProvider _logs = null!;
    private ILoggerFactory _loggers = null!;
    private List<DomainEvent> _events = null!;

    [SetUp]
    public void SetUp()
    {
        _logs = new CapturingLoggerProvider();
        _loggers = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs));
        _events = new List<DomainEvent>();
    }

    [TearDown]
    public void TearDown()
    {
        _loggers.Dispose();
        _logs.Dispose();
    }

    private const string AnthropicRate = "{\"type\":\"error\",\"error\":{\"type\":\"rate_limit_error\",\"message\":\"MARKER-7f3a too many requests\"}}";
    private const string AnthropicCredits = "{\"type\":\"error\",\"error\":{\"type\":\"invalid_request_error\",\"message\":\"Your credit balance is too low. MARKER-7f3a\"}}";
    private const string AnthropicBadRequest = "{\"type\":\"error\",\"error\":{\"type\":\"invalid_request_error\",\"message\":\"messages.0: MARKER-7f3a\"}}";
    private const string OpenAiQuota = "{\"error\":{\"message\":\"MARKER-7f3a\",\"type\":\"insufficient_quota\",\"code\":\"insufficient_quota\"}}";
    private const string OpenAiRate = "{\"error\":{\"message\":\"MARKER-7f3a Please try again in 1.5s\",\"type\":\"tokens\",\"code\":\"rate_limit_exceeded\"}}";
    private const string GeminiRate = "[{\"error\":{\"code\":429,\"message\":\"MARKER-7f3a\",\"status\":\"RESOURCE_EXHAUSTED\",\"details\":[{\"retryDelay\":\"36s\"}]}}]";
    private const string UnknownCode = "{\"error\":{\"message\":\"MARKER-7f3a\",\"type\":\"MARKER-7f3a\",\"code\":\"MARKER-7f3a\"}}";
    private const string PastDue = "{\"error\":{\"message\":\"MARKER-7f3a a payment is past due\"}}";
    private const string StreamError = "event: error\ndata: {\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"MARKER-7f3a\"}}\n\n";

    // The failure code and status decide retry (429, 5xx and 0) or the next provider (the rest).
    [TestCase("anthropic", 429, Json, AnthropicRate, "PROVIDER_ERROR", 429)]
    [TestCase("anthropic", 400, Json, AnthropicCredits, "QUOTA_EXHAUSTED", 402)]
    [TestCase("anthropic", 400, Json, AnthropicBadRequest, "PROVIDER_ERROR", 400)]
    [TestCase("anthropic", 529, Stream, StreamError, "PROVIDER_ERROR", 529)]
    [TestCase("anthropic", 503, Json, PastDue, "PROVIDER_ERROR", 403)]
    [TestCase("openai", 429, Json, OpenAiQuota, "QUOTA_EXHAUSTED", 402)]
    [TestCase("openai", 429, Json, OpenAiRate, "PROVIDER_ERROR", 429)]
    [TestCase("openai", 429, Json, GeminiRate, "PROVIDER_ERROR", 429)]
    [TestCase("openai", 500, Json, UnknownCode, "PROVIDER_ERROR", 500)]
    [TestCase("openai", 503, Stream, StreamError, "PROVIDER_ERROR", 503)]
    [TestCase("openai", 502, "text/html", "<html>MARKER-7f3a</html>", "PROVIDER_ERROR", 502)]
    // A success status with a reply that is not JSON: a failed call that is retried, as before.
    [TestCase("anthropic", 200, Stream, StreamError, "PROVIDER_ERROR", 0)]
    [TestCase("anthropic", 200, Json, "the MARKER-7f3a", "PROVIDER_ERROR", 0)]
    [TestCase("openai", 200, Stream, "data: {\"error\":{\"message\":\"MARKER-7f3a\"}}\n\n", "PROVIDER_ERROR", 0)]
    [TestCase("openai", 200, Json, "failed: MARKER-7f3a", "PROVIDER_ERROR", 0)]
    // A success status with an error object: an empty reply, as before.
    [TestCase("openai", 200, Json, OpenAiRate, "EMPTY_REPLY", 422)]
    public async Task AProvidersErrorText_ReachesNothing_AndTheFailureKeepsItsMeaning(
        string provider, int status, string type, string body, string code, int bodyStatus)
    {
        var run = await Agent(provider, status, type, body).RunAsync(new ManagedAgentRequest
        {
            TenantId = Guid.NewGuid(), Role = "developer", Prompt = "do the thing", CorrelationId = "corr-1",
            Params = new LlmCallParams { MaxTokens = 4096, Temperature = 0.7 },
        });

        run.Success.Should().BeFalse();
        run.FailureCode.Should().Be(code);
        run.HttpStatusCode.Should().Be(bodyStatus);
        run.FailureReason.Should().NotBeNullOrWhiteSpace();

        // What the API answers with, and the engine variables made from it.
        var wire = JsonSerializer.Serialize(new LlmCallResponseMapper().ToResponse(run), JsonSerializerOptions.Web);
        var received = JsonSerializer.Deserialize<LlmCallApiResponse>(wire, JsonSerializerOptions.Web)!;
        var variables = CallLlmInlineActivity.MapResponseToVariables(received, provider, "a-model", 1, 5, DateTime.UtcNow);
        variables.Diagnostic.HttpStatusCode.Should().Be(bodyStatus);

        foreach (var written in new[] { JsonSerializer.Serialize(run), wire, JsonSerializer.Serialize(variables) }
            .Concat(_events.Select(e => JsonSerializer.Serialize(e)))
            .Concat(_logs.Entries.Select(e => e.Message + e.Exception)))
        {
            written.Should().NotContain(Marker);
        }
        _events.Should().Contain(e => e.Type == AgentRunEventTypes.Failed);
        _logs.Entries.Should().NotBeEmpty();
    }

    // The two single-turn calls (the conversation summarizer) read their own responses.
    [TestCase("anthropic", 429, AnthropicRate)]
    [TestCase("openai", 429, OpenAiRate)]
    [TestCase("anthropic", 200, "the MARKER-7f3a")]
    [TestCase("openai", 200, "the MARKER-7f3a")]
    public async Task TheSummarizersCall_KeepsTheErrorTextToo(string provider, int status, string body)
    {
        var runner = Runner(status, Json, body);
        using var http = new HttpClient(new Answer(status, Json, body));
        var config = new LlmProviderConfig { Name = provider, BaseUrl = "https://provider.test", ApiKey = "k" };
        string written;
        try
        {
            var response = provider == "anthropic"
                ? await runner.CallAnthropicMessages(http, config, "m", "system", "user", 100, 0, null)
                : await runner.CallOpenAiCompatible(http, config, "m", "system", "user", 100, 0, null);
            response.Success.Should().BeFalse();
            response.HttpStatusCode.Should().Be(status);
            written = JsonSerializer.Serialize(response);
        }
        catch (Exception ex) when (status == 200)
        {
            written = ex.ToString(); // the context compactor logs it
        }
        written.Should().NotContain(Marker);
    }

    // The provider session path records and logs the exception it gets.
    [TestCase("anthropic", 429, AnthropicRate)]
    [TestCase("openai", 200, "the MARKER-7f3a")]
    public async Task AProviderSessionsCall_KeepsTheErrorTextToo(string provider, int status, string body)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(new Answer(status, Json, body)) { BaseAddress = new Uri("https://provider.test") });
        var client = new HttpProviderClient(
            factory.Object, Mock.Of<IProviderPricingService>(), _loggers.CreateLogger<HttpProviderClient>());

        var act = async () => await client.InvokeAsync(provider, "m", new ExecuteRequest("h", "user", null, null), default);

        (await act.Should().ThrowAsync<Exception>()).Which.ToString().Should().NotContain(Marker);
        _logs.Entries.Should().NotBeEmpty();
        string.Concat(_logs.Entries.Select(e => e.Message + e.Exception)).Should().NotContain(Marker);
    }

    private InlineToolLoopRunner Runner(int status, string type, string body)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new Answer(status, type, body)));
        return new InlineToolLoopRunner(_loggers.CreateLogger<InlineToolLoopRunner>(), factory.Object, configuration: null,
            sanitizer: null, autonomyGate: new CatalogDefaultToolLoopAutonomyGate(), toolRegistry: null,
            toolCallValidator: null, contextCompactor: null, eventEmitter: null, parallelExecutor: null, credentialResolver: null);
    }

    private ManagedAgent Agent(string provider, int status, string type, string body)
    {
        var resolver = new Mock<IAgentResolverService>();
        resolver.Setup(r => r.ResolveForRoleAsync("developer", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedAgentConfig
            {
                Role = "developer", Handle = "tamma-developer", Provider = provider,
                Model = provider == "anthropic" ? "claude-sonnet-4" : "gpt-4o",
                Temperature = 0.7, MaxTokens = 4096, TokenBudget = 100_000, SystemPrompt = "You are a developer.",
                AgentId = Guid.NewGuid(), AgentVersion = 1, Source = "system-public",
            });
        var gate = new Mock<ISaaSProviderGate>();
        gate.Setup(g => g.InspectAsync(It.IsAny<ProviderGateContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProviderGateDecision.Allow(ProviderAuthModel.ApiKey));
        var budget = new Mock<IBudgetGuard>();
        budget.Setup(b => b.IsWithinBudgetAsync(It.IsAny<Guid?>(), It.IsAny<decimal>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var credentials = new Mock<IProviderCredentialResolver>();
        credentials.Setup(c => c.ResolveAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderCredential("test-key", CredentialSource.Platform, "platform:key", null));
        var events = new Mock<IEventRepository>();
        events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>())).ReturnsAsync((DomainEvent e) => { _events.Add(e); return e; });
        return new ManagedAgent(gate.Object, budget.Object, resolver.Object, credentials.Object, Runner(status, type, body),
            Mock.Of<IProviderPricingService>(), new PassthroughProviderMarkupEngine(), Mock.Of<IUsageEmitter>(),
            events.Object, _loggers.CreateLogger<ManagedAgent>());
    }

    // The JSON reader's own exception quotes the text it stopped at.
    [TestCase("text MARKER-7f3a")]
    [TestCase("false MARKER-7f3a")]
    [TestCase("nope MARKER-7f3a")]
    [TestCase("data: {\"error\":\"MARKER-7f3a\"}")]
    [TestCase("")]
    public async Task AReplyThatIsNotJson_ThrowsWithoutItsText(string body)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        var act = async () => await ProviderResponse.ReadJsonAsync(response);
        var thrown = (await act.Should().ThrowAsync<InvalidDataException>()).Which;
        thrown.ToString().Should().NotContain(Marker).And.Contain("HTTP 200");
        thrown.InnerException.Should().BeNull();
    }

    private sealed class Answer(int status, string type, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, type) });
    }
}
