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
/// Review of #742: the server's tool loop (<see cref="InlineToolLoopRunner"/>) took
/// <c>enableToolLoop</c> and never used it, so a call that asked for no tools was still offered
/// the agent's tools, and they ran. With the flag off the model is now offered no tools, gets one
/// call, and a tool call it makes anyway runs nothing.
/// </summary>
[TestFixture]
public class ToolLoopToolsOffTests
{
    private const string Model = "claude-sonnet-4-20250514";

    [Test]
    public async Task With_tools_off_the_model_is_offered_none_and_gets_one_call()
    {
        var handler = new Scripted(EndTurn("answer"));
        var (read, shell, registry) = Registry();
        var runner = NewRunner(handler, registry);

        var result = await runner.RunAsync(
            "anthropic", Config(), Model, "system", "user", 4096, 0.7,
            BothTools(), enableToolLoop: false, new ToolLoopConfig(), "corr-off", repair: null, trailContext: null, CancellationToken.None);

        result.Response.ResponseText.Should().Be("answer");
        handler.Bodies.Should().ContainSingle();
        Offered(handler.Bodies[0]).Should().BeEmpty("the caller asked for no tools");
    }

    [Test]
    public async Task With_tools_off_no_tool_runs_even_when_the_model_asks_for_one()
    {
        var handler = new Scripted(ToolUse(("tc-1", "shell_execute", "{\"command\":\"ls\"}"), ("tc-2", "file_read", "{\"path\":\"a\"}")), EndTurn("done"));
        var (read, shell, registry) = Registry();
        var runner = NewRunner(handler, registry);

        var result = await runner.RunAsync(
            "anthropic", Config(), Model, "system", "user", 4096, 0.7,
            BothTools(), enableToolLoop: false, new ToolLoopConfig(), "corr-off", repair: null, trailContext: null, CancellationToken.None);

        read.Verify(e => e.ExecuteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        shell.Verify(e => e.ExecuteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        handler.Bodies.Should().ContainSingle("with tools off the runner makes one call");
        result.ChangedTools.Should().BeEmpty();
    }

    [Test]
    public async Task With_tools_on_the_tools_are_offered()
    {
        var handler = new Scripted(EndTurn("answer"));
        var (_, _, registry) = Registry();
        var runner = NewRunner(handler, registry);

        await runner.RunAsync(
            "anthropic", Config(), Model, "system", "user", 4096, 0.7,
            BothTools(), enableToolLoop: true, new ToolLoopConfig(), "corr-on", repair: null, trailContext: null, CancellationToken.None);

        Offered(handler.Bodies[0]).Should().Equal("file_read", "shell_execute");
    }

    // ── Helpers ───────────────────────────────────────────────────────

    private static List<ResolvedTool> BothTools() => new()
    {
        new() { Name = "file_read", Description = "Read a file" },
        new() { Name = "shell_execute", Description = "Run a command" },
    };

    private static (Mock<IToolExecutor> Read, Mock<IToolExecutor> Shell, ToolExecutorRegistry Registry) Registry()
    {
        var read = Tool("file_read");
        var shell = Tool("shell_execute");
        return (read, shell, new ToolExecutorRegistry(new[] { read.Object, shell.Object }, NullLogger<ToolExecutorRegistry>.Instance));
    }

    private static Mock<IToolExecutor> Tool(string name)
    {
        var mock = new Mock<IToolExecutor>();
        mock.SetupGet(e => e.ToolName).Returns(name);
        mock.SetupGet(e => e.Description).Returns($"{name} tool");
        mock.SetupGet(e => e.InputSchema).Returns(new Dictionary<string, object>());
        mock.Setup(e => e.ExecuteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string id, string _, CancellationToken _) => Task.FromResult(new ToolExecutionResult(id, name, true, "ok", 1)));
        return mock;
    }

    // The dial is at its top, so the autonomy gate would let both tools run: only the tools-off
    // rule can stop them.
    private static InlineToolLoopRunner NewRunner(HttpMessageHandler handler, IToolExecutorRegistry registry)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
        return new InlineToolLoopRunner(NullLogger<InlineToolLoopRunner>.Instance, factory.Object, configuration: null,
            sanitizer: null, autonomyGate: new CatalogDefaultToolLoopAutonomyGate(dial: 100), toolRegistry: registry,
            toolCallValidator: null, contextCompactor: null, eventEmitter: null, parallelExecutor: null, credentialResolver: null);
    }

    private static LlmProviderConfig Config() => new()
    {
        Name = "anthropic", BaseUrl = "https://api.anthropic.com", ApiKey = "test-key", TimeoutSeconds = 120,
    };

    private static List<string> Offered(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array
            ? tools.EnumerateArray().Select(t => t.GetProperty("name").GetString()!).ToList()
            : new List<string>();
    }

    private static string EndTurn(string text) => JsonSerializer.Serialize(new
    {
        content = new[] { new { type = "text", text } },
        stop_reason = "end_turn",
        usage = new { input_tokens = 10, output_tokens = 5 },
        model = Model,
    });

    private static string ToolUse(params (string Id, string Name, string ArgsJson)[] calls) => JsonSerializer.Serialize(new
    {
        content = calls.Select(c => (object)new { type = "tool_use", id = c.Id, name = c.Name, input = JsonDocument.Parse(c.ArgsJson).RootElement }).ToArray(),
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
