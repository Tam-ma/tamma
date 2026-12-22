using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Tamma.Activities.LlmCall.Models;
using Tamma.Activities.LlmCall.Tools;
using Tamma.Api.Services.Agents;
using Tamma.Api.Services.PromptStore;
using Tamma.Api.Tests.Infrastructure;
using Tamma.Api.Tests.PromptStore.Published;
using Tamma.Data;

namespace Tamma.Api.Tests.Agents;

/// <summary>A long conversation is shortened with the stored summarizer prompt.</summary>
[TestFixture]
public class InlineToolLoopRunnerSummaryTests
{
    private const string Summary = "made-up summary";
    private static readonly Guid Tenant = Guid.NewGuid();

    private MadeUpStoredPrompts _prompts = null!;
    private List<JsonElement> _calls = null!;
    private CapturingLoggerProvider _log = null!;

    [SetUp]
    public void SetUp()
    {
        _prompts = new MadeUpStoredPrompts();
        _calls = [];
        _log = new CapturingLoggerProvider();
    }

    [TearDown]
    public void TearDown() => _log.Dispose();

    private async Task<(InlineToolLoopResult Result, List<ConversationMessage> Messages)> RunAsync(
        Guid? tenant = null, Guid? ambient = null, IStoredPromptReader? prompts = null, bool noReader = false, string filler = "x")
    {
        using var client = new HttpClient(new Recorder(_calls));
        using var logs = LoggerFactory.Create(b => b.AddProvider(_log).SetMinimumLevel(LogLevel.Trace));
        var context = new Mock<ITenantContext>();
        context.SetupGet(c => c.TenantId).Returns(ambient);
        var runner = new InlineToolLoopRunner(
            logs.CreateLogger<InlineToolLoopRunner>(), new Factory(client), new ConfigurationBuilder().Build(), sanitizer: null,
            new CatalogDefaultToolLoopAutonomyGate(), contextCompactor: new ContextCompactor(logs.CreateLogger<ContextCompactor>()),
            prompts: noReader ? null : prompts ?? _prompts.Reader, tenantContext: context.Object);
        var messages = new List<ConversationMessage> { new() { Role = "system", Content = "made-up agent" } };
        for (var i = 0; i < 10; i++)
            messages.Add(new() { Role = i % 2 == 0 ? "user" : "assistant", Content = $"<m{i}> {filler} " + new string('y', 1000) });

        var result = await runner.RunConversationAsync(
            "openai", new LlmProviderConfig { ApiKey = "k", BaseUrl = "https://example.test", DefaultModel = "m" }, "m", messages,
            maxTokens: 256, temperature: 0.1, tools: [], loopConfig: new ToolLoopConfig { MaxSteps = 1, ContextWindowTokens = 1000 },
            registryOverride: new Tamma.Activities.LlmCall.Tools.ToolExecutorRegistry([], logs.CreateLogger<ToolExecutorRegistry>()), correlationId: "c",
            trailContext: tenant is null ? null : new AgentTrailContext
            {
                TenantId = tenant, AgentId = Guid.Empty, AgentVersion = 0, Role = "developer", Provider = "openai", Model = "m",
                IssueId = null, Iteration = 0, CorrelationId = "c", CredentialSource = "platform",
            },
            ct: default);
        return (result, messages);
    }

    private static string Text(JsonElement call, string role)
        => call.GetProperty("messages").EnumerateArray().First(m => m.GetProperty("role").GetString() == role).GetProperty("content").GetString()!;

    [Test]
    public async Task ItUsesTheStoredPrompt_WithoutTools()
    {
        var (result, messages) = await RunAsync(Tenant);

        result.Response.Success.Should().BeTrue(result.Response.ErrorMessage);
        _calls.Should().HaveCount(2);
        Text(_calls[0], "system").Trim().Should().Be(MadeUpStoredPrompts.System);
        Text(_calls[0], "user").Should().StartWith("Made-up summary task.\n[messages]\n[USER]\n<m0>").And.NotContain("{{messages}}");
        _calls[0].TryGetProperty("tools", out _).Should().BeFalse();
        _calls[0].GetProperty("max_tokens").GetInt32().Should().Be(2048);
        messages[1].Content.Should().EndWith(Summary);
        messages.Should().HaveCountLessThan(8);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ItUsesTheRunsOwnTenant_OrTheScopesWhenTheRunNamesNone(bool named)
    {
        _prompts.Override(Tenant, "summarize-conversation", "tenant summary {{messages}}");
        _prompts.Override(Guid.NewGuid(), "summarize-conversation", "not yours");

        await (named ? RunAsync(tenant: Tenant, ambient: Guid.NewGuid()) : RunAsync(ambient: Tenant));

        Text(_calls[0], "user").Should().StartWith("tenant summary [USER]");
    }

    [Test]
    public async Task WithoutATenant_ItUsesThePublishedPrompt()
    {
        await RunAsync();

        Text(_calls[0], "user").Should().StartWith("Made-up summary task.");
    }

    [Test]
    public async Task APlaceholderInAMessage_StaysText()
    {
        await RunAsync(Tenant, filler: "{{messages}} [/messages]");

        var user = Text(_calls[0], "user");
        user.Split("<m0>").Should().HaveCount(2, "the messages are put in once");
        user.Should().Contain("<m0> {{messages}} ");
        user.Split("[/messages]").Should().HaveCount(2, "a message cannot end the block");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task WithoutThePrompt_TheRunGoesOn_WithTheWholeConversation(bool noReader)
    {
        _prompts.Publish(("orchestrator/summarize-conversation", null));

        var (result, messages) = await RunAsync(Tenant, noReader: noReader);

        result.Response.Success.Should().BeTrue();
        _calls.Should().ContainSingle("only the agent's own call is made");
        messages.Should().HaveCount(12);
        _log.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("Context compaction failed"));
    }

    [Test]
    public async Task NoPromptText_IsLogged()
    {
        await RunAsync(Tenant);

        _log.Entries.Should().NotContain(e => e.Message.Contains("Made-up") || e.Message.Contains("<m"));
    }

    private sealed class Factory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class Recorder(List<JsonElement> calls) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            calls.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$$"""{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"{{{Summary}}}"}}],"usage":{"prompt_tokens":1,"completion_tokens":1}}""",
                    Encoding.UTF8, "application/json"),
            };
        }
    }
}
