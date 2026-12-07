using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.LlmCall.Models;
using Tamma.Activities.LlmCall.Tools;
using Tamma.Activities.ToolExecution;
using Tamma.Api.Services.Agents;

namespace Tamma.Activities.Tests.Actions;

/// <summary>
/// Port of Tamma Desktop #595 to the server's own tool loop (<see cref="InlineToolLoopRunner"/>):
/// an agent's tool calls are decided under the dial the tenant set, not the shipped 70.
/// <c>shell_execute</c> is level 80. With the tenant's dial at 85 the call runs; at 75 it is
/// denied; a dial that cannot be read runs nothing automatically. Before the fix the loop
/// always decided at 70, so the dial-85 call was denied.
/// </summary>
[TestFixture]
public class ToolLoopTenantDialTests
{
    private const string Model = "claude-sonnet-4-20250514";

    [TestCase(85, true)]
    [TestCase(80, true)]
    [TestCase(75, false)]
    public async Task A_shell_call_is_decided_under_the_tenants_dial(int dial, bool runs)
    {
        var (executed, bodies) = await RunShellCallAsync(new FixedDial(dial));

        if (runs)
        {
            executed.Should().Equal(new[] { "shell_execute" }, $"shell_execute is level 80 and the tenant's dial is {dial}");
            bodies[1].Should().NotContain("denied by autonomy policy");
        }
        else
        {
            executed.Should().BeEmpty($"shell_execute is level 80, above the tenant's dial {dial}");
            bodies[1].Should().Contain("denied by autonomy policy").And.Contain($"current autonomy level {dial}");
        }
    }

    [Test]
    public async Task The_dial_is_read_once_per_loop()
    {
        var dial = new FixedDial(85);

        await RunShellCallAsync(dial, calls: 3);

        dial.Reads.Should().Be(1);
    }

    [Test]
    public async Task A_dial_that_cannot_be_read_runs_nothing_automatically()
    {
        var (executed, bodies) = await RunShellCallAsync(new FixedDial(null), tool: "file_read");

        executed.Should().BeEmpty("even a level-1 read is not run on a guessed dial");
        bodies[1].Should().Contain("denied by autonomy policy");
    }

    [Test]
    public async Task Without_a_dial_source_the_shipped_dial_still_applies()
    {
        var (executed, _) = await RunShellCallAsync(dialSource: null);

        executed.Should().BeEmpty("the shipped dial is 70 and shell_execute is level 80");
    }

    private static async Task<(List<string> Executed, List<string> Bodies)> RunShellCallAsync(
        IToolLoopDialSource? dialSource, string tool = "shell_execute", int calls = 1)
    {
        var executed = new List<string>();
        var turns = Enumerable.Range(1, calls)
            .Select(i => ToolUse(($"tc-{i}", tool, """{"command":"npm test","path":"README.md"}""")))
            .Append(EndTurn("done"))
            .ToArray();
        var handler = new SequencedCapturingHandler(turns);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
        var registry = new ToolExecutorRegistry(
            new IToolExecutor[] { new StubTool("shell_execute", executed), new StubTool("file_read", executed) },
            NullLogger<ToolExecutorRegistry>.Instance);
        var runner = new InlineToolLoopRunner(
            NullLogger<InlineToolLoopRunner>.Instance, factory.Object, configuration: null, sanitizer: null,
            autonomyGate: new CatalogDefaultToolLoopAutonomyGate(), toolRegistry: registry, dialSource: dialSource);

        await runner.RunAsync(
            "anthropic", new LlmProviderConfig { Name = "anthropic", BaseUrl = "https://api.anthropic.com", ApiKey = "test-key", TimeoutSeconds = 120 },
            Model, "sys", "user", 4096, 0.7, tools: null, enableToolLoop: true, new ToolLoopConfig(), "corr-dial",
            repair: null, trailContext: null, CancellationToken.None);
        return (executed, handler.CapturedBodies);
    }

    private sealed class FixedDial(int? dial) : IToolLoopDialSource
    {
        public int Reads { get; private set; }

        public Task<int?> ResolveAsync(CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(dial);
        }
    }

    private sealed class StubTool(string name, List<string> executed) : IToolExecutor
    {
        public string ToolName => name;
        public string Description => $"stub {name}";
        public Dictionary<string, object> InputSchema => new();
        public ToolDescriptor Descriptor => ToolDescriptor.Default;
        public Task<ToolExecutionResult> ExecuteAsync(string toolCallId, string argumentsJson, CancellationToken cancellationToken = default)
        {
            executed.Add(name);
            return Task.FromResult(new ToolExecutionResult(toolCallId, name, true, $"{name} ok", 1));
        }
    }

    private static string EndTurn(string text) => JsonSerializer.Serialize(new
    {
        content = new[] { new { type = "text", text } },
        stop_reason = "end_turn",
        usage = new { input_tokens = 5, output_tokens = 2 },
        model = Model,
    });

    private static string ToolUse(params (string Id, string Name, string ArgsJson)[] calls) => JsonSerializer.Serialize(new
    {
        content = calls.Select(c => new
        {
            type = "tool_use",
            id = c.Id,
            name = c.Name,
            input = JsonSerializer.Deserialize<JsonElement>(c.ArgsJson),
        }).ToArray<object>(),
        stop_reason = "tool_use",
        usage = new { input_tokens = 10, output_tokens = 5 },
        model = Model,
    });

    private sealed class SequencedCapturingHandler(params string[] bodies) : HttpMessageHandler
    {
        public List<string> CapturedBodies { get; } = new();
        private int _index;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CapturedBodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            var body = _index < bodies.Length ? bodies[_index] : bodies[^1];
            _index++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }
}
