using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.LlmCall;
using Tamma.Activities.LlmCall.Models;
using Tamma.Activities.LlmCall.Tools;
using Tamma.Activities.Security;
using Tamma.Api.Services.Agents;

namespace Tamma.Api.Tests.Agents;

/// <summary>
/// Story 32-5 (AC4) — runner-level coverage of the agentic tool loop, now the
/// single home of the loop (extracted VERBATIM from
/// <c>CallLlmInlineActivity.AgenticToolLoop</c>). Drives
/// <see cref="IInlineToolLoopRunner.RunAsync"/> end-to-end through a scripted
/// <see cref="IHttpClientFactory"/> and asserts the loop's behavioural
/// invariants: multi-turn round-trips, tool execution + result feedback,
/// cumulative token totals, completed-turn count, maxSteps exhaustion, and
/// LLM-output sanitization. <c>CallLlmInlineActivitySanitizationTests</c>
/// remains the unchanged regression net proving no behaviour drift in the move.
/// </summary>
[TestFixture]
public class InlineToolLoopRunnerTests
{
    private const string Model = "claude-sonnet-4-20250514";

    // =====================================================================
    // Happy path: tool_use → tool execution → end_turn (two turns)
    // =====================================================================

    [Test]
    public async Task RunAsync_MultiTurn_ExecutesTool_FeedsResultBack_ThenCompletes()
    {
        // Turn 1: LLM asks for a tool. Turn 2: LLM returns final text.
        var turn1 = BuildAnthropicToolUseResponse(
            text: "Let me look that up.",
            toolCalls: new() { ("tc-1", "file_read", new { path = "README.md" }) },
            inputTokens: 100, outputTokens: 40);
        var turn2 = BuildAnthropicEndTurnResponse("All done.", inputTokens: 120, outputTokens: 30);

        var factory = ScriptedFactory(turn1, turn2);
        var executor = ToolMock("file_read",
            (id, _) => Task.FromResult(new ToolExecutionResult(id, "file_read", true, "file contents here", 5)));
        var registry = new ToolExecutorRegistry(new[] { executor.Object }, NullLogger<ToolExecutorRegistry>.Instance);

        var runner = NewRunner(factory, registry);
        var tools = new List<ResolvedTool> { new() { Name = "file_read", Description = "Read a file" } };

        var result = await runner.RunAsync(
            "anthropic", Config(), Model, "system", "user", 4096, 0.7,
            tools, enableToolLoop: true, new ToolLoopConfig(), "corr-1", repair: null, trailContext: null, CancellationToken.None);

        result.Response.Success.Should().BeTrue();
        result.Response.ResponseText.Should().Be("All done.");
        result.Turns.Should().Be(2, "one tool_use turn + one final end_turn turn");
        result.Exhausted.Should().BeFalse();
        // Cumulative token totals across both turns.
        result.InputTokens.Should().Be(220);
        result.OutputTokens.Should().Be(70);
        // The tool was actually invoked once.
        executor.Verify(e => e.ExecuteAsync("tc-1", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // =====================================================================
    // Single-turn: end_turn immediately (no tools)
    // =====================================================================

    [Test]
    public async Task RunAsync_EndTurnImmediately_OneTurn_NotExhausted()
    {
        var factory = ScriptedFactory(BuildAnthropicEndTurnResponse("hi", 10, 5));
        var runner = NewRunner(factory, registry: null);

        var result = await runner.RunAsync(
            "anthropic", Config(), Model, "system", "user", 4096, 0.7,
            tools: null, enableToolLoop: true, new ToolLoopConfig(), "corr-2", repair: null, trailContext: null, CancellationToken.None);

        result.Response.Success.Should().BeTrue();
        result.Turns.Should().Be(1);
        result.Exhausted.Should().BeFalse();
        result.InputTokens.Should().Be(10);
        result.OutputTokens.Should().Be(5);
    }

    // =====================================================================
    // Exhaustion: every turn is tool_use, capped by MaxSteps
    // =====================================================================

    [Test]
    public async Task RunAsync_AllToolUse_HitsMaxSteps_ReportsExhausted()
    {
        // Both scripted responses are tool_use; MaxSteps = 2 forces exhaustion.
        var toolUse = BuildAnthropicToolUseResponse(
            "thinking", new() { ("tc-x", "file_read", new { path = "a" }) }, 50, 20);
        var factory = ScriptedFactory(toolUse, toolUse);
        var executor = ToolMock("file_read",
            (id, _) => Task.FromResult(new ToolExecutionResult(id, "file_read", true, "x", 1)));
        var registry = new ToolExecutorRegistry(new[] { executor.Object }, NullLogger<ToolExecutorRegistry>.Instance);

        var runner = NewRunner(factory, registry);
        var tools = new List<ResolvedTool> { new() { Name = "file_read", Description = "Read" } };

        var result = await runner.RunAsync(
            "anthropic", Config(), Model, "system", "user", 4096, 0.7,
            tools, enableToolLoop: true, new ToolLoopConfig { MaxSteps = 2 }, "corr-3", repair: null, trailContext: null, CancellationToken.None);

        result.Exhausted.Should().BeTrue();
        result.Turns.Should().Be(2);
        result.InputTokens.Should().Be(100);
        result.OutputTokens.Should().Be(40);
    }

    // =====================================================================
    // Output sanitization runs on tool output fed back to the LLM
    // =====================================================================

    [Test]
    public async Task RunAsync_SanitizesToolOutput_BeforeFeedingBackToLlm()
    {
        var turn1 = BuildAnthropicToolUseResponse(
            "", new() { ("tc-1", "file_read", new { path = "x" }) }, 10, 5);
        var turn2 = BuildAnthropicEndTurnResponse("done", 10, 5);

        // Capture the SECOND request body — it must carry the SANITIZED tool result.
        var handler = new SequencedCapturingHandler(turn1, turn2);
        var factory = FactoryFor(handler);
        var executor = ToolMock("file_read",
            (id, _) => Task.FromResult(new ToolExecutionResult(
                id, "file_read", true, "var xs = new List<string>();\0hello", 1)));
        var registry = new ToolExecutorRegistry(new[] { executor.Object }, NullLogger<ToolExecutorRegistry>.Instance);

        var runner = NewRunner(factory, registry, sanitizer: new ContentSanitizer());
        var tools = new List<ResolvedTool> { new() { Name = "file_read", Description = "Read" } };

        await runner.RunAsync(
            "anthropic", Config(), Model, "system", "user", 4096, 0.7,
            tools, enableToolLoop: true, new ToolLoopConfig(), "corr-4", repair: null, trailContext: null, CancellationToken.None);

        handler.CapturedBodies.Should().HaveCount(2);
        handler.CapturedBodies[1].Should().NotContain("\\u0000", "tool output is sanitized (null bytes removed) before feedback");
        handler.CapturedBodies[1].Should().Contain(");hello");
        // The file content itself reaches the model intact (JSON may escape the angle brackets).
        (handler.CapturedBodies[1].Contains("List<string>")
            || handler.CapturedBodies[1].Contains("List\\u003Cstring\\u003E"))
            .Should().BeTrue("code read by a tool keeps its type arguments");
    }

    // =====================================================================
    // Provider HTTP failure breaks the loop and surfaces the status
    // =====================================================================

    [Test]
    public async Task RunAsync_ProviderHttpError_BreaksLoop_PreservesStatusCode()
    {
        var handler = new StatusHandler(HttpStatusCode.TooManyRequests, "rate limited");
        var runner = NewRunner(FactoryFor(handler), registry: null);

        var result = await runner.RunAsync(
            "anthropic", Config(), Model, "system", "user", 4096, 0.7,
            tools: null, enableToolLoop: true, new ToolLoopConfig(), "corr-5", repair: null, trailContext: null, CancellationToken.None);

        result.Response.Success.Should().BeFalse();
        result.Response.HttpStatusCode.Should().Be(429, "the upstream status is preserved for RetryCheck");
        result.Turns.Should().Be(0);
        result.Exhausted.Should().BeFalse();
    }

    // A provider's limit body is read far enough to find its retry hint and status when they
    // come late (Gemini puts them after the first 500 characters).
    [Test]
    public async Task RunAsync_ProviderHttpError_ReadsALongLimitBody()
    {
        var body = "{\"error\":{\"message\":\"You exceeded your current quota, please check your plan and billing details. "
            + new string('x', 900) + " Please retry in 36.5s.\",\"status\":\"RESOURCE_EXHAUSTED\"}}";
        var runner = NewRunner(FactoryFor(new StatusHandler(HttpStatusCode.TooManyRequests, body)), registry: null);

        var result = await runner.RunAsync(
            "anthropic", Config(), Model, "system", "user", 4096, 0.7,
            tools: null, enableToolLoop: true, new ToolLoopConfig(), "corr-6", repair: null, trailContext: null, CancellationToken.None);

        var error = result.Response.ProviderError!;
        error.Limit.Should().Be(Tamma.Core.Text.ProviderLimitKind.RateLimited);
        error.Code.Should().Be("RESOURCE_EXHAUSTED");
        error.ResetsAt.Should().BeCloseTo(DateTimeOffset.UtcNow.AddSeconds(36.5), TimeSpan.FromSeconds(20));
    }

    // Port of tamma-desktop #598 (rounds 2-3): the loop records each tool it ran that
    // may change something (not read-only in the action catalog), so a call that fails
    // after one is never run again on another provider.
    [TestCase("file_write", "{\"path\":\"a.txt\",\"content\":\"x\"}", true)]
    [TestCase("shell_execute", "{\"command\":\"ls\"}", true)]
    [TestCase("git_operations", "{\"subcommand\":\"push\"}", true)]
    [TestCase("git_operations", "{\"subcommand\":\"branch\",\"args\":\"-D old\"}", true)]
    [TestCase("git_operations", "{\"subcommand\":\"status\"}", false)]
    [TestCase("file_read", "{\"path\":\"a.txt\"}", false)]
    public async Task RunAsync_AToolThatMayChangeSomething_IsRecordedBeforeAFailure(string tool, string args, bool changes)
    {
        // The dial is at its top so the gate lets every tool here run (shell_execute needs 80).
        var turn1 = BuildAnthropicToolUseResponse(
            "working", new() { ("tc-1", tool, System.Text.Json.JsonDocument.Parse(args).RootElement) }, 10, 5);
        var handler = new ThenFailHandler(turn1, HttpStatusCode.ServiceUnavailable);
        var executor = ToolMock(tool, (id, _) => Task.FromResult(new ToolExecutionResult(id, tool, true, "ok", 1)));
        var registry = new ToolExecutorRegistry(new[] { executor.Object }, NullLogger<ToolExecutorRegistry>.Instance);
        var runner = NewRunner(FactoryFor(handler), registry, gate: new CatalogDefaultToolLoopAutonomyGate(dial: 100));
        var tools = new List<ResolvedTool> { new() { Name = tool, Description = tool } };

        var result = await runner.RunAsync(
            "anthropic", Config(), Model, "system", "user", 4096, 0.7,
            tools, enableToolLoop: true, new ToolLoopConfig(), "corr-598", repair: null, trailContext: null, CancellationToken.None);

        result.Response.Success.Should().BeFalse();
        executor.Verify(e => e.ExecuteAsync("tc-1", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        if (changes) result.ChangedTools.Should().Equal(tool);
        else result.ChangedTools.Should().BeEmpty("a read changes nothing, so another provider may run the call");
    }

    // Port of tamma-desktop #621: the loop records what the attempt did (each call with the
    // first line of its result, the files it wrote, and whether anything may have reached
    // outside the workspace), so a workspace-only attempt can be handed over.
    [TestCase("file_write", "{\"path\":\"src/a.js\",\"content\":\"x\"}", false, "src/a.js")]
    [TestCase("git_operations", "{\"subcommand\":\"commit\"}", false, null)]
    [TestCase("git_operations", "{\"subcommand\":\"push\"}", true, null)]
    [TestCase("shell_execute", "{\"command\":\"ls\"}", true, null)]
    public async Task RunAsync_TheAttemptIsRecorded_ForAHandOver(string tool, string args, bool outside, string? file)
    {
        var turn1 = BuildAnthropicToolUseResponse(
            "working", new() { ("tc-1", tool, System.Text.Json.JsonDocument.Parse(args).RootElement) }, 10, 5);
        var handler = new ThenFailHandler(turn1, HttpStatusCode.ServiceUnavailable);
        var executor = ToolMock(tool, (id, _) => Task.FromResult(new ToolExecutionResult(id, tool, true, "done\nsecond line", 1)));
        var registry = new ToolExecutorRegistry(new[] { executor.Object }, NullLogger<ToolExecutorRegistry>.Instance);
        var runner = NewRunner(FactoryFor(handler), registry, gate: new CatalogDefaultToolLoopAutonomyGate(dial: 100));
        var tools = new List<ResolvedTool> { new() { Name = tool, Description = tool } };

        var result = await runner.RunAsync(
            "anthropic", Config(), Model, "system", "user", 4096, 0.7,
            tools, enableToolLoop: true, new ToolLoopConfig(), "corr-621", repair: null, trailContext: null, CancellationToken.None);

        result.Attempt.Should().NotBeNull();
        result.Attempt!.ReachedOutside.Should().Be(outside);
        result.Attempt.ChangedFiles.Should().Equal(file is null ? Array.Empty<string>() : new[] { file });
        result.Attempt.Steps.Should().ContainSingle().Which.Should().StartWith(tool).And.EndWith(": ok — done");
    }

    // Review of the #621 port: on the parallel path, a tool with no executor never runs, so it
    // is not recorded (as on the sequential path).
    [Test]
    public async Task RunAsync_Parallel_AToolWithNoExecutor_IsNotRecorded()
    {
        var turn1 = BuildAnthropicToolUseResponse(
            "working", new() { ("tc-1", "Write", JsonDocument.Parse("{\"path\":\"src/a.cs\",\"content\":\"x\"}").RootElement) }, 10, 5);
        var handler = new ThenFailHandler(turn1, HttpStatusCode.ServiceUnavailable);
        var executor = ToolMock("file_read", (id, _) => Task.FromResult(new ToolExecutionResult(id, "file_read", true, "ok", 1)));
        var registry = new ToolExecutorRegistry(new[] { executor.Object }, NullLogger<ToolExecutorRegistry>.Instance);
        var runner = new InlineToolLoopRunner(NullLogger<InlineToolLoopRunner>.Instance, FactoryFor(handler), configuration: null,
            sanitizer: null, autonomyGate: new CatalogDefaultToolLoopAutonomyGate(dial: 100), toolRegistry: registry,
            toolCallValidator: null, contextCompactor: null, eventEmitter: null,
            parallelExecutor: new Tamma.Activities.ToolExecution.ParallelToolExecutor(NullLogger<Tamma.Activities.ToolExecution.ParallelToolExecutor>.Instance),
            credentialResolver: null);
        var tools = new List<ResolvedTool> { new() { Name = "Write", Description = "write" } };

        var result = await runner.RunAsync(
            "anthropic", Config(), Model, "system", "user", 4096, 0.7,
            tools, enableToolLoop: true, new ToolLoopConfig { EnableParallelTools = true }, "corr-621", repair: null, trailContext: null, CancellationToken.None);

        result.ChangedTools.Should().BeEmpty("a tool that never ran changed nothing");
        result.Attempt!.ChangedFiles.Should().BeEmpty();
    }

    [Test]
    public async Task RunAsync_AToolTheGateDenies_IsNotRun_AndNotRecorded()
    {
        // The default dial (70) is below shell_execute's 80, so the gate denies it.
        var turn1 = BuildAnthropicToolUseResponse(
            "working", new() { ("tc-1", "shell_execute", JsonDocument.Parse("{\"command\":\"ls\"}").RootElement) }, 10, 5);
        var handler = new ThenFailHandler(turn1, HttpStatusCode.ServiceUnavailable);
        var executor = ToolMock("shell_execute", (id, _) => Task.FromResult(new ToolExecutionResult(id, "shell_execute", true, "ok", 1)));
        var registry = new ToolExecutorRegistry(new[] { executor.Object }, NullLogger<ToolExecutorRegistry>.Instance);
        var runner = NewRunner(FactoryFor(handler), registry);
        var tools = new List<ResolvedTool> { new() { Name = "shell_execute", Description = "shell" } };

        var result = await runner.RunAsync(
            "anthropic", Config(), Model, "system", "user", 4096, 0.7,
            tools, enableToolLoop: true, new ToolLoopConfig(), "corr-598", repair: null, trailContext: null, CancellationToken.None);

        executor.Verify(e => e.ExecuteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        result.ChangedTools.Should().BeEmpty("a tool that never ran changed nothing");
    }

    // A throw after a change (a network error, a timeout) still says which tools ran.
    [TestCase("file_write", "{\"path\":\"a.txt\",\"content\":\"x\"}", true)]
    [TestCase("file_read", "{\"path\":\"a.txt\"}", false)]
    public async Task RunAsync_AThrowAfterAChange_CarriesTheTools(string tool, string args, bool changes)
    {
        var turn1 = BuildAnthropicToolUseResponse(
            "working", new() { ("tc-1", tool, JsonDocument.Parse(args).RootElement) }, 10, 5);
        var handler = new ThenThrowHandler(turn1, new HttpRequestException("connection reset"));
        var executor = ToolMock(tool, (id, _) => Task.FromResult(new ToolExecutionResult(id, tool, true, "ok", 1)));
        var registry = new ToolExecutorRegistry(new[] { executor.Object }, NullLogger<ToolExecutorRegistry>.Instance);
        var runner = NewRunner(FactoryFor(handler), registry);
        var tools = new List<ResolvedTool> { new() { Name = tool, Description = tool } };

        var act = () => runner.RunAsync(
            "anthropic", Config(), Model, "system", "user", 4096, 0.7,
            tools, enableToolLoop: true, new ToolLoopConfig(), "corr-598", repair: null, trailContext: null, CancellationToken.None);

        if (changes)
        {
            var thrown = await act.Should().ThrowAsync<ToolLoopFailedAfterChangeException>();
            thrown.Which.ChangedTools.Should().Equal(tool);
            thrown.Which.InnerException.Should().BeOfType<HttpRequestException>();
        }
        else
        {
            await act.Should().ThrowAsync<HttpRequestException>("a throw after only reads is passed on as it was");
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // Helpers
    // ─────────────────────────────────────────────────────────────────────

    private static InlineToolLoopRunner NewRunner(
        IHttpClientFactory factory, IToolExecutorRegistry? registry, IContentSanitizer? sanitizer = null,
        IToolLoopAutonomyGate? gate = null) =>
        new(NullLogger<InlineToolLoopRunner>.Instance, factory, configuration: null,
            sanitizer: sanitizer, autonomyGate: gate ?? new CatalogDefaultToolLoopAutonomyGate(),
            toolRegistry: registry,
            toolCallValidator: null, contextCompactor: null,
            eventEmitter: null, parallelExecutor: null, credentialResolver: null);

    private static LlmProviderConfig Config() => new()
    {
        Name = "anthropic",
        BaseUrl = "https://api.anthropic.com",
        ApiKey = "test-key",
        TimeoutSeconds = 120
    };

    private static Mock<IToolExecutor> ToolMock(
        string name, Func<string, string, Task<ToolExecutionResult>> handler)
    {
        var mock = new Mock<IToolExecutor>();
        mock.SetupGet(e => e.ToolName).Returns(name);
        mock.SetupGet(e => e.Description).Returns($"{name} tool");
        mock.SetupGet(e => e.InputSchema).Returns(new Dictionary<string, object>());
        mock.Setup(e => e.ExecuteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string id, string args, CancellationToken _) => handler(id, args));
        return mock;
    }

    private static IHttpClientFactory ScriptedFactory(params string[] responseBodies) =>
        FactoryFor(new SequencedCapturingHandler(responseBodies));

    private static IHttpClientFactory FactoryFor(HttpMessageHandler handler)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        return factory.Object;
    }

    private static string BuildAnthropicToolUseResponse(
        string text, List<(string Id, string Name, object Input)> toolCalls,
        int inputTokens, int outputTokens)
    {
        var contentBlocks = new List<object>();
        if (!string.IsNullOrEmpty(text))
            contentBlocks.Add(new { type = "text", text });
        foreach (var (id, name, input) in toolCalls)
            contentBlocks.Add(new { type = "tool_use", id, name, input });

        return JsonSerializer.Serialize(new
        {
            content = contentBlocks,
            stop_reason = "tool_use",
            usage = new { input_tokens = inputTokens, output_tokens = outputTokens },
            model = Model
        });
    }

    private static string BuildAnthropicEndTurnResponse(string text, int inputTokens, int outputTokens) =>
        JsonSerializer.Serialize(new
        {
            content = new[] { new { type = "text", text } },
            stop_reason = "end_turn",
            usage = new { input_tokens = inputTokens, output_tokens = outputTokens },
            model = Model
        });

    /// <summary>Returns scripted bodies in order; captures each request body for assertions.</summary>
    private sealed class SequencedCapturingHandler(params string[] bodies) : HttpMessageHandler
    {
        public List<string> CapturedBodies { get; } = new();
        private int _index;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CapturedBodies.Add(request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken));

            var body = _index < bodies.Length ? bodies[_index] : bodies[^1];
            _index++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            };
        }
    }

    /// <summary>Returns <paramref name="first"/>, then the given non-success status.</summary>
    private sealed class ThenFailHandler(string first, HttpStatusCode status) : HttpMessageHandler
    {
        private int _calls;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_calls++ == 0
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(first, System.Text.Encoding.UTF8, "application/json")
                }
                : new HttpResponseMessage(status)
                {
                    Content = new StringContent("overloaded", System.Text.Encoding.UTF8, "application/json")
                });
    }

    /// <summary>Answers the first request, then throws.</summary>
    private sealed class ThenThrowHandler(string first, Exception error) : HttpMessageHandler
    {
        private int _calls;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            _calls++ == 0
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(first, System.Text.Encoding.UTF8, "application/json")
                })
                : Task.FromException<HttpResponseMessage>(error);
    }

    /// <summary>Always returns the given non-success status.</summary>
    private sealed class StatusHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            });
    }
}
