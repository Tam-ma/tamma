using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.LlmCall.Models;
using Tamma.Activities.LlmCall.Tools;
using Tamma.Activities.ToolExecution;
using Tamma.Api.Services.Actions;
using Tamma.Api.Services.Agents;
using Tamma.Core.Documents.Policy;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Activities.Tests.Actions;

/// <summary>
/// Port of Tamma Desktop #595 to the server's own tool loop (<see cref="InlineToolLoopRunner"/>):
/// an agent's tool calls are decided under the dial the tenant set, not the shipped 70.
/// <c>shell_execute</c> is level 80. With the tenant's dial at 85 the call runs; at 75 it is
/// denied; a dial that cannot be read refuses every call, with no grant, remembered answer or
/// ask standing in for it. Before the fix the loop always decided at 70, so the dial-85 call was
/// denied.
/// </summary>
[TestFixture]
public class ToolLoopTenantDialTests
{
    private const string Model = "claude-sonnet-4-20250514";

    private static readonly Guid Tenant = Guid.Parse("7a1e0000-0000-4000-8000-000000000001");

    [TestCase(85, true)]
    [TestCase(80, true)]
    [TestCase(75, false)]
    public async Task A_shell_call_is_decided_under_the_tenants_dial(int dial, bool runs)
    {
        var (executed, bodies) = await RunAsync(new Harness(new FixedDial(dial)));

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

    [TestCase(20, false)]
    [TestCase(25, true)]
    public async Task A_dial_below_the_shipped_70_tightens_file_writes(int dial, bool runs)
    {
        var (executed, bodies) = await RunAsync(new Harness(new FixedDial(dial)), tool: "file_write");

        if (runs) executed.Should().Equal(new[] { "file_write" }, "file_write is level 25");
        else
        {
            executed.Should().BeEmpty($"file_write is level 25, above the tenant's dial {dial}; the shipped 70 would have run it");
            bodies[1].Should().Contain($"current autonomy level {dial}");
        }
    }

    [Test]
    public async Task The_dial_is_read_once_per_loop()
    {
        var dial = new FixedDial(85);

        var (executed, _) = await RunAsync(new Harness(dial), calls: 3);

        executed.Should().HaveCount(3, "each of the three turns ran its shell call");
        dial.Reads.Should().Be(1);
    }

    [Test]
    public async Task A_loop_with_no_tool_call_reads_no_dial()
    {
        var dial = new FixedDial(85);

        await RunAsync(new Harness(dial), calls: 0);

        dial.Reads.Should().Be(0);
    }

    [Test]
    public async Task Each_loop_reads_the_dial_again()
    {
        var dial = new FixedDial(75);
        var harness = new Harness(dial);

        var (first, _) = await RunAsync(harness);
        dial.Value = 85;
        var (second, _) = await RunAsync(harness);

        first.Should().BeEmpty("the tenant's dial was 75");
        second.Should().Equal(new[] { "shell_execute" }, "the tenant raised its dial to 85 before the next loop");
    }

    [Test]
    public async Task Above_the_dial_a_remembered_allow_runs_the_call()
    {
        // The control for the next test: this harness's memory does answer an above-the-dial call.
        var harness = new Harness(new FixedDial(75), rememberedAllow: true);

        var (executed, _) = await RunAsync(harness);

        executed.Should().Equal(new[] { "shell_execute" });
        harness.Memory.Verify(m => m.RecallAsync(Tenant, null, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task A_dial_that_cannot_be_read_refuses_every_call_with_no_grant_memory_or_ask()
    {
        var harness = new Harness(new FixedDial(null), rememberedAllow: true, grant: true);

        var (executed, bodies) = await RunAsync(harness, tool: "shell_execute");
        var (read, _) = await RunAsync(new Harness(new FixedDial(null)), tool: "file_read");

        executed.Should().BeEmpty("a remembered allow and a grant do not stand in for the tenant's dial");
        read.Should().BeEmpty("even a level-1 read does not run on a guessed dial");
        bodies[1].Should().Contain("autonomy level just now").And.NotContain("current autonomy level 0");
        harness.Ledger.VerifyNoOtherCalls();
        harness.Memory.VerifyNoOtherCalls();
    }

    [Test]
    public async Task The_real_dial_source_failing_refuses_the_call_and_the_loop_goes_on()
    {
        foreach (var failure in new Exception[] { new InvalidOperationException("tenant db down"), new OperationCanceledException("db timeout") })
        {
            var source = new TenantToolLoopDialSource(new ThrowingRules(failure), new FakeTenant(Tenant), NullLogger<TenantToolLoopDialSource>.Instance);

            var (executed, bodies) = await RunAsync(new Harness(source));

            executed.Should().BeEmpty();
            bodies.Should().HaveCount(2, "the loop answered the model and finished rather than failing the call");
            bodies[1].Should().Contain("autonomy level just now");
        }
    }

    [Test]
    public async Task A_dial_source_that_throws_refuses_the_call_and_the_loop_goes_on()
    {
        var (executed, bodies) = await RunAsync(new Harness(new ThrowingDial()));

        executed.Should().BeEmpty();
        bodies[1].Should().Contain("autonomy level just now");
    }

    [Test]
    public async Task Without_a_dial_source_the_shipped_dial_still_applies()
    {
        var (executed, bodies) = await RunAsync(new Harness(dialSource: null));
        var (read, _) = await RunAsync(new Harness(dialSource: null), tool: "file_read");

        executed.Should().BeEmpty("the shipped dial is 70 and shell_execute is level 80");
        bodies[1].Should().Contain("current autonomy level 70");
        read.Should().Equal(new[] { "file_read" });
    }

    private sealed class Harness
    {
        public Harness(IToolLoopDialSource? dialSource, bool rememberedAllow = false, bool grant = false)
        {
            DialSource = dialSource;
            if (grant)
                Ledger.Setup(l => l.TryConsumeAsync(Tenant, null, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new ActionAuthorization { Id = Guid.NewGuid(), TenantId = Tenant, Scope = "correlation-standing" });
            if (rememberedAllow)
                Memory.Setup(m => m.RecallAsync(Tenant, null, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new ApprovalMemoryEntry { Id = Guid.NewGuid(), TenantId = Tenant, ShapeKey = "k", ShapeDisplay = "npm test", Decision = "allow" });
            var events = new Mock<IEventRepository>();
            events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>())).ReturnsAsync((DomainEvent e) => e);
            Events = new ActionGateEventsService(events.Object);
            Broker = new ToolLoopAuthorizationBroker(Ledger.Object, new GovernancePrincipalResolver(new FakeTenant(Tenant)), null, Memory.Object);
        }

        public IToolLoopDialSource? DialSource { get; }
        public Mock<IActionAuthorizationLedger> Ledger { get; } = new();
        public Mock<IApprovalMemoryStore> Memory { get; } = new();
        public ActionGateEventsService Events { get; }
        public ToolLoopAuthorizationBroker Broker { get; }
    }

    private static async Task<(List<string> Executed, List<string> Bodies)> RunAsync(
        Harness harness, string tool = "shell_execute", int calls = 1)
    {
        var executed = new List<string>();
        var turns = Enumerable.Range(1, calls)
            .Select(i => ToolUse(($"tc-{i}", tool, """{"command":"npm test","path":"README.md","content":"x"}""")))
            .Append(EndTurn("done"))
            .ToArray();
        var handler = new SequencedCapturingHandler(turns);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
        var registry = new ToolExecutorRegistry(
            new IToolExecutor[] { new StubTool("shell_execute", executed), new StubTool("file_read", executed), new StubTool("file_write", executed) },
            NullLogger<ToolExecutorRegistry>.Instance);
        var runner = new InlineToolLoopRunner(
            NullLogger<InlineToolLoopRunner>.Instance, factory.Object, configuration: null, sanitizer: null,
            autonomyGate: new CatalogDefaultToolLoopAutonomyGate(), toolRegistry: registry,
            actionGateEvents: harness.Events, authorizationBroker: harness.Broker, dialSource: harness.DialSource);

        await runner.RunAsync(
            "anthropic", new LlmProviderConfig { Name = "anthropic", BaseUrl = "https://api.anthropic.com", ApiKey = "test-key", TimeoutSeconds = 120 },
            Model, "sys", "user", 4096, 0.7, tools: null, enableToolLoop: true, new ToolLoopConfig(), "corr-dial",
            repair: null, trailContext: null, CancellationToken.None);
        return (executed, handler.CapturedBodies);
    }

    private sealed class ThrowingDial : IToolLoopDialSource
    {
        public Task<int?> ResolveAsync(CancellationToken ct) => throw new InvalidOperationException("dial source broke");
    }

    private sealed class ThrowingRules(Exception failure) : IAcceptanceRulesResolver
    {
        public Task<ResolvedAcceptanceRules> ResolveBaseForTenantAsync(Guid tenantId, CancellationToken ct = default) => throw failure;
        public Task<ResolvedAcceptanceRules> ResolveAsync(Guid? userId, Tamma.Core.Documents.DocumentTypeKey documentType, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ResolvedAcceptanceRules> ResolveForTenantAsync(Guid tenantId, Tamma.Core.Documents.DocumentTypeKey documentType, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ResolvedAcceptanceRules> ResolveBaseAsync(Guid? userId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeTenant(Guid tenant) : ITenantContext
    {
        public Guid? TenantId { get; private set; } = tenant;
        public void SetTenantId(Guid tenantId) => TenantId = tenantId;
        public void ClearTenantId() => TenantId = null;
    }

    private sealed class FixedDial(int? dial) : IToolLoopDialSource
    {
        public int? Value { get; set; } = dial;
        public int Reads { get; private set; }

        public Task<int?> ResolveAsync(CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(Value);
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
