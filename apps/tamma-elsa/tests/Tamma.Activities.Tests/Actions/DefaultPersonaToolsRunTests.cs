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
/// Review of #744 (critical): default personas serve tenants. The API host's own tools
/// (<c>file_read</c>, <c>file_write</c>, <c>search_code</c>, <c>shell_execute</c>,
/// <c>git_operations</c>, <c>run_tests</c>) act on the host, which holds the app's DLLs, its
/// settings and its secrets, so a tenant's model, steerable by an issue body, must never get them.
/// A default persona with tools on is offered only the tenant's read-only <c>git_read</c>; a host
/// tool is refused for any tenant at any dial, and without a safe workspace for anyone.
/// </summary>
[TestFixture]
public class DefaultPersonaToolsRunTests
{
    private const string Model = "claude-sonnet-4-20250514";
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly string[] AppDirs = { "/app" };

    [TestCase("developer")]
    [TestCase("senior_developer")]
    [TestCase("tester")]
    [TestCase("devops")]
    [TestCase("security")]
    [TestCase("architect")]
    [TestCase("tech_writer")]
    public void A_default_persona_with_tools_on_is_offered_only_the_mediated_repo_read(string role)
    {
        var set = Build(DefaultAgentConfig.ForRole(role).Tools, Tenant, workspaceRoot: "/work/repo");

        set.Offered.Select(t => t.Name).Should().Equal("git_read");
        set.Offered[0].InputSchema.Should().NotBeNull("the model needs a signature to call it");
        set.Registry.GetAll().Select(e => e.ToolName).Should().Equal("git_read");
        set.Refused.Should().BeEmpty();
    }

    [TestCase("shell_execute")]
    [TestCase("file_write")]
    [TestCase("file_read")]
    [TestCase("search_code")]
    [TestCase("git_operations")]
    [TestCase("run_tests")]
    [TestCase("Bash")]
    [TestCase("Write")]
    [TestCase("Edit")]
    public void A_custom_agent_naming_a_host_tool_is_refused(string name)
    {
        // Even with a workspace set: a tenant's agent never gets the host.
        var set = Build(new[] { name, "Read" }, Tenant, workspaceRoot: "/work/repo");

        set.Refused.Should().ContainSingle().Which.Should().Be(
            new RefusedTool(name, ToolExecutionNames.ToApiTool(name)!, HostToolAccess.TenantAgent));
        set.Offered.Select(t => t.Name).Should().Equal("git_read");
        set.Registry.GetAll().Select(e => e.ToolName).Should().Equal("git_read");
    }

    [TestCase(0)]
    [TestCase(50)]
    [TestCase(100)]
    public async Task A_refused_host_tool_does_not_run_at_any_dial(int dial)
    {
        var host = Registry(out _, out var shell);
        var set = AgentToolSet.Build(new[] { "shell_execute", "Read" }, Tenant, "corr", null, host,
            new FakeRepoRead(), "/work/repo", AppDirs);
        // The model calls the refused tool anyway.
        var handler = new Scripted(ToolUse("tc-1", "shell_execute", "{\"command\":\"env\"}"), EndTurn("done"));
        var runner = NewRunner(handler, host, new FixedDial(dial));

        await runner.RunWithToolsAsync(
            "anthropic", Config(), Model, "system", "user", 4096, 0.7,
            set.Offered, set.Registry, new ToolLoopConfig(), "corr", repair: null, trailContext: null, CancellationToken.None);

        shell.Verify(e => e.ExecuteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestCase(null, HostToolAccess.WorkspaceRootUnset)]
    [TestCase("", HostToolAccess.WorkspaceRootUnset)]
    [TestCase("/app", HostToolAccess.WorkspaceRootIsApp)]
    [TestCase("/app/", HostToolAccess.WorkspaceRootIsApp)]
    [TestCase("/app/wwwroot", HostToolAccess.WorkspaceRootIsApp)]
    [TestCase("/", HostToolAccess.WorkspaceRootIsApp)]
    public void A_host_tool_is_refused_without_a_safe_workspace_even_with_no_tenant(string? root, string reason)
    {
        var set = Build(new[] { "file_read" }, tenantId: null, workspaceRoot: root);

        set.Refused.Should().ContainSingle().Which.Reason.Should().Be(reason);
        set.Registry.GetAll().Should().BeEmpty();
    }

    [Test]
    public void A_host_tool_runs_with_no_tenant_and_a_workspace_outside_the_app()
    {
        var set = Build(new[] { "file_read" }, tenantId: null, workspaceRoot: "/work/repo");

        set.Refused.Should().BeEmpty();
        set.Registry.GetAll().Select(e => e.ToolName).Should().Equal("file_read");
    }

    [Test]
    public void Read_runs_as_nothing_without_a_tenant_or_a_factory()
    {
        Build(new[] { "Read" }, tenantId: null, workspaceRoot: "/work/repo").Registry.GetAll().Should().BeEmpty();
        AgentToolSet.Build(new[] { "Read" }, Tenant, "corr", null, Registry(out _, out _), repoRead: null,
            "/work/repo", AppDirs).Registry.GetAll().Should().BeEmpty();
    }

    [Test]
    public async Task A_default_personas_Read_call_runs_the_tenants_git_read()
    {
        var repoRead = new FakeRepoRead();
        var host = Registry(out var fileRead, out _);
        var set = AgentToolSet.Build(DefaultAgentConfig.ForRole("developer").Tools, Tenant, "corr-read", null, host,
            repoRead, "/work/repo", AppDirs);
        var handler = new Scripted(
            ToolUse("tc-1", "git_read", "{\"operation\":\"file_content\",\"owner\":\"o\",\"repo\":\"r\",\"path\":\"README.md\"}"),
            EndTurn("read it"));
        var runner = NewRunner(handler, host, new FixedDial(100));

        var result = await runner.RunWithToolsAsync(
            "anthropic", Config(), Model, "system", "user", 4096, 0.7,
            set.Offered, set.Registry, new ToolLoopConfig(), "corr-read", repair: null, trailContext: null, CancellationToken.None);

        repoRead.Created.Should().ContainSingle().Which.Should().Be(Tenant);
        repoRead.Executor.Verify(e => e.ExecuteAsync("tc-1", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        fileRead.Verify(e => e.ExecuteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        result.Response.ResponseText.Should().Be("read it");
    }

    // ── Helpers ───────────────────────────────────────────────────────

    private static AgentToolSet Build(IReadOnlyList<string> names, Guid? tenantId, string? workspaceRoot) =>
        AgentToolSet.Build(names, tenantId, "corr", null, Registry(out _, out _), new FakeRepoRead(), workspaceRoot, AppDirs);

    private sealed class FakeRepoRead : IRepoReadToolFactory
    {
        public Mock<IToolExecutor> Executor { get; } = Tool("git_read");
        public List<Guid> Created { get; } = new();

        public IToolExecutor Create(Guid tenantId, string correlationId, string? issueId)
        {
            Created.Add(tenantId);
            return Executor.Object;
        }
    }

    private sealed class FixedDial(int dial) : IToolLoopDialSource
    {
        public Task<int?> ResolveAsync(CancellationToken ct) => Task.FromResult<int?>(dial);
    }

    private static ToolExecutorRegistry Registry(out Mock<IToolExecutor> fileRead, out Mock<IToolExecutor> shell)
    {
        fileRead = Tool("file_read");
        shell = Tool("shell_execute");
        return new ToolExecutorRegistry(
            new[] { fileRead.Object, Tool("file_write").Object, Tool("search_code").Object, shell.Object,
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

    private static InlineToolLoopRunner NewRunner(HttpMessageHandler handler, IToolExecutorRegistry registry, IToolLoopDialSource dial)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
        return new InlineToolLoopRunner(NullLogger<InlineToolLoopRunner>.Instance, factory.Object, configuration: null,
            sanitizer: null, autonomyGate: new CatalogDefaultToolLoopAutonomyGate(), toolRegistry: registry,
            toolCallValidator: null, contextCompactor: null, eventEmitter: null, parallelExecutor: null, credentialResolver: null,
            dialSource: dial);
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
