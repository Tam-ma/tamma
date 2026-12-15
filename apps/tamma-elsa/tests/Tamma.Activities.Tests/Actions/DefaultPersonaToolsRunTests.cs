using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.LlmCall.Models;
using Tamma.Activities.LlmCall.Tools;
using Tamma.Api.Services.Agents;

namespace Tamma.Activities.Tests.Actions;

/// <summary>
/// The shipped default personas name their tools the Claude Code way (<c>Read</c>, <c>Write</c>,
/// <c>Edit</c>, <c>Bash</c>, <c>Grep</c>, <c>Glob</c>), but the API's executors are keyed on
/// registry names (<c>file_read</c>, …). So the model was offered <c>Read</c>, called it, and got
/// "Unknown tool": a default persona never read a file. <c>ManagedAgent.ToResolvedTools</c> now
/// offers the registry names, with the executor's description and schema.
/// </summary>
[TestFixture]
public class DefaultPersonaToolsRunTests
{
    private const string Model = "claude-sonnet-4-20250514";

    [TestCase("developer")]
    [TestCase("tester")]
    [TestCase("security")]
    [TestCase("devops")]
    [TestCase("architect")]
    [TestCase("senior_developer")]
    [TestCase("tech_writer")]
    public void Every_tool_a_default_persona_offers_has_an_executor_and_a_schema(string role)
    {
        var registry = Registry(out _);
        var offered = Offer(role, registry);

        offered.Should().NotBeEmpty();
        foreach (var tool in offered)
        {
            registry.GetExecutor(tool.Name).Should().NotBeNull($"'{tool.Name}' is offered to {role}, so it must run");
            tool.InputSchema.Should().NotBeNull($"'{tool.Name}' needs a schema for the model to call it");
        }
    }

    [Test]
    public async Task A_default_personas_Read_call_runs_file_read()
    {
        var registry = Registry(out var fileRead);
        var offered = Offer("developer", registry);
        // The model calls the tool it was offered for "Read" (the first in the persona's list).
        var readName = offered[0].Name;
        var handler = new Scripted(
            ToolUse("tc-1", readName, "{\"path\":\"README.md\"}"),
            EndTurn("read it"));
        var runner = NewRunner(handler, registry);

        var result = await runner.RunAsync(
            "anthropic", Config(), Model, "system", "user", 4096, 0.7,
            offered, enableToolLoop: true, new ToolLoopConfig(), "corr-read", repair: null, trailContext: null, CancellationToken.None);

        fileRead.Verify(e => e.ExecuteAsync("tc-1", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        handler.Bodies[1].Should().NotContain("Unknown tool");
        result.Response.ResponseText.Should().Be("read it");
    }

    // ── Helpers ───────────────────────────────────────────────────────

    private static IReadOnlyList<ResolvedTool> Offer(string role, IToolExecutorRegistry registry)
    {
        var agent = (ManagedAgent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ManagedAgent));
        SetField(agent, "_toolRegistry", registry);
        SetField(agent, "_logger", NullLogger<ManagedAgent>.Instance);
        var method = typeof(ManagedAgent).GetMethod(
            "ToResolvedTools", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var config = DefaultAgentConfig.ForRole(role);
        var request = new ManagedAgentRequest { Role = role, Prompt = "p", CorrelationId = "c", EnableToolLoop = true };
        var resolved = new ResolvedAgentConfig { Role = role, Handle = "h", Provider = "anthropic", Model = Model, Tools = config.Tools };
        return (IReadOnlyList<ResolvedTool>?)method.Invoke(agent, new object?[] { request, resolved }) ?? Array.Empty<ResolvedTool>();
    }

    private static void SetField(object target, string name, object value) =>
        typeof(ManagedAgent).GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(target, value);

    private static ToolExecutorRegistry Registry(out Mock<IToolExecutor> fileRead)
    {
        fileRead = Tool("file_read");
        return new ToolExecutorRegistry(
            new[] { fileRead.Object, Tool("file_write").Object, Tool("search_code").Object, Tool("shell_execute").Object,
                    Tool("git_operations").Object, Tool("run_tests").Object },
            NullLogger<ToolExecutorRegistry>.Instance);
    }

    private static Mock<IToolExecutor> Tool(string name)
    {
        var mock = new Mock<IToolExecutor>();
        mock.SetupGet(e => e.ToolName).Returns(name);
        mock.SetupGet(e => e.Description).Returns($"{name} tool");
        mock.SetupGet(e => e.InputSchema).Returns(new Dictionary<string, object> { ["type"] = "object", ["properties"] = new Dictionary<string, object>() });
        mock.Setup(e => e.ExecuteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string id, string _, CancellationToken _) => Task.FromResult(new ToolExecutionResult(id, name, true, "contents", 1)));
        return mock;
    }

    private static InlineToolLoopRunner NewRunner(HttpMessageHandler handler, IToolExecutorRegistry registry)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
        return new InlineToolLoopRunner(NullLogger<InlineToolLoopRunner>.Instance, factory.Object, configuration: null,
            sanitizer: null, autonomyGate: new CatalogDefaultToolLoopAutonomyGate(), toolRegistry: registry,
            toolCallValidator: null, contextCompactor: null, eventEmitter: null, parallelExecutor: null, credentialResolver: null);
    }

    private static LlmProviderConfig Config() => new()
    {
        Name = "anthropic", BaseUrl = "https://api.anthropic.com", ApiKey = "test-key", TimeoutSeconds = 120,
    };

    private static string EndTurn(string text) => JsonSerializer.Serialize(new
    {
        content = new[] { new { type = "text", text } },
        stop_reason = "end_turn",
        usage = new { input_tokens = 10, output_tokens = 5 },
        model = Model,
    });

    private static string ToolUse(string id, string name, string argsJson) => JsonSerializer.Serialize(new
    {
        content = new object[] { new { type = "tool_use", id, name, input = JsonDocument.Parse(argsJson).RootElement } },
        stop_reason = "tool_use",
        usage = new { input_tokens = 10, output_tokens = 5 },
        model = Model,
    });

    private sealed class Scripted(params string[] bodies) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();
        private int _index;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
            var body = _index < bodies.Length ? bodies[_index] : bodies[^1];
            _index++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        }
    }
}
