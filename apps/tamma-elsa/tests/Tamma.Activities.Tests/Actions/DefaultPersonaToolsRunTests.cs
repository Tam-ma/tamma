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
    private const string RunRepo = "acme/app";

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
        var set = AgentToolSet.Build(new[] { "shell_execute", "Read" }, Tenant, "corr", null, RunRepo, host,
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
        AgentToolSet.Build(new[] { "Read" }, Tenant, "corr", null, RunRepo, Registry(out _, out _), repoRead: null,
            "/work/repo", AppDirs).Registry.GetAll().Should().BeEmpty();
    }

    [Test]
    public async Task A_default_personas_Read_call_runs_the_tenants_git_read()
    {
        var repoRead = new FakeRepoRead();
        var host = Registry(out var fileRead, out _);
        var set = AgentToolSet.Build(DefaultAgentConfig.ForRole("developer").Tools, Tenant, "corr-read", null, RunRepo, host,
            repoRead, "/work/repo", AppDirs);
        var handler = new Scripted(
            ToolUse("tc-1", "git_read", "{\"operation\":\"file_content\",\"owner\":\"acme\",\"repo\":\"app\",\"path\":\"README.md\"}"),
            EndTurn("read it"));
        var runner = NewRunner(handler, host, new FixedDial(100));

        var result = await runner.RunWithToolsAsync(
            "anthropic", Config(), Model, "system", "user", 4096, 0.7,
            set.Offered, set.Registry, new ToolLoopConfig(), "corr-read", repair: null, trailContext: null, CancellationToken.None);

        repoRead.Created.Should().ContainSingle().Which.Should().Be((Tenant, RunRepo));
        repoRead.Executor.Verify(e => e.ExecuteAsync("tc-1", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        fileRead.Verify(e => e.ExecuteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        result.Response.ResponseText.Should().Be("read it");
    }

    // ── Re-review of #744: git_read is pinned to the run's repository ──

    [TestCase(null)]
    [TestCase("")]
    [TestCase("not-a-repo")]
    [TestCase("a/b/c")]
    public void A_call_with_no_repository_gets_no_repo_tool(string? repository)
    {
        var set = Build(DefaultAgentConfig.ForRole("developer").Tools, Tenant, "/work/repo", repository);

        set.Offered.Should().BeEmpty("not even a bare entry the model could reach for");
        set.Registry.GetAll().Should().BeEmpty();
    }

    [Test]
    public async Task The_pinned_git_read_refuses_another_repository_and_records_it()
    {
        var platforms = new Mock<Tamma.Platforms.Abstractions.IPlatformResolver>(MockBehavior.Strict);
        var events = new RecordingEvents();
        var factory = new GitReadToolFactory(platforms.Object, events.Object, NullLogger<GitReadToolFactory>.Instance);
        var tool = factory.Create(Tenant, RunRepo, "corr", "TAM-1")!;

        var result = await tool.ExecuteAsync("tc-1",
            "{\"operation\":\"file_content\",\"owner\":\"acme\",\"repo\":\"secrets\",\"path\":\"keys.txt\"}");

        result.Success.Should().BeFalse();
        result.Output.Should().Contain("acme/app").And.Contain("acme/secrets");
        platforms.VerifyNoOtherCalls(); // the platform was never asked
        var refused = events.Appended.Should().ContainSingle(e => e.Type == AgentRunEventTypes.ToolRefused).Subject;
        refused.TenantId.Should().Be(Tenant);
        var data = JsonDocument.Parse(refused.Data!).RootElement;
        data.GetProperty("reason").GetString().Should().Be(HostToolAccess.OtherRepository);
        data.GetProperty("asked").GetString().Should().Be("acme/secrets");
    }

    [TestCase("acme", "app")]
    [TestCase("ACME", "App")]
    public async Task The_pinned_git_read_reads_the_runs_repository(string owner, string repo)
    {
        var platforms = new Mock<Tamma.Platforms.Abstractions.IPlatformResolver>(MockBehavior.Loose);
        var events = new RecordingEvents();
        var tool = new GitReadToolFactory(platforms.Object, events.Object, NullLogger<GitReadToolFactory>.Instance)
            .Create(Tenant, RunRepo, "corr", null)!;

        await tool.ExecuteAsync("tc-1",
            $"{{\"operation\":\"repo\",\"owner\":\"{owner}\",\"repo\":\"{repo}\"}}");

        // Past the pin, the tool goes to the tenant's platform connection.
        platforms.Verify(p => p.ResolveForTenantAsync(Tenant, It.IsAny<CancellationToken>()), Times.Once);
        events.Appended.Should().BeEmpty();
    }

    // Security review of a649472d: the path and ref go into the platform URL, so a dot segment
    // or an encoded character could step outside /repos/acme/app/ past the pin.
    [TestCase("../../other/secret/contents/keys.txt", "main")]
    [TestCase("src/../../../other/secret", "main")]
    [TestCase("./README.md", "main")]
    [TestCase("/repos/other/secret/contents/x", "main")]
    [TestCase("src//x", "main")]
    [TestCase("%2e%2e/other", "main")]
    [TestCase("src\\..\\x", "main")]
    [TestCase("README.md?ref=x", "main")]
    [TestCase("README.md#x", "main")]
    [TestCase("README.md", "../../other")]
    [TestCase("README.md", "main?x=1")]
    [TestCase("README.md", "/refs/heads/main")]
    [TestCase("README.md", "main%2F..")]
    public async Task The_pinned_git_read_refuses_a_path_or_ref_that_could_leave_the_repository(string path, string gitRef)
    {
        var platforms = new Mock<Tamma.Platforms.Abstractions.IPlatformResolver>(MockBehavior.Loose);
        var tool = new GitReadToolFactory(platforms.Object, new RecordingEvents().Object, NullLogger<GitReadToolFactory>.Instance)
            .Create(Tenant, RunRepo, "corr", null)!;
        var args = JsonSerializer.Serialize(new { operation = "file_content", owner = "acme", repo = "app", path, @ref = gitRef });

        var result = await tool.ExecuteAsync("tc-1", args);

        result.Success.Should().BeFalse();
        result.Output.Should().Contain("Refused");
    }

    [TestCase("src/app/Program.cs", "main")]
    [TestCase("README.md", "feature/x-1")]
    [TestCase(".github/workflows/ci.yml", "v1.2.3")]
    public void Plain_paths_and_refs_pass(string path, string gitRef)
    {
        Tamma.Api.Services.Orchestrator.Tools.GitReadTool.IsSafeRepoPath(path).Should().BeTrue();
        Tamma.Api.Services.Orchestrator.Tools.GitReadTool.IsSafeRef(gitRef).Should().BeTrue();
    }

    [Test]
    public void The_factory_builds_no_tool_without_a_repository()
    {
        new GitReadToolFactory(new Mock<Tamma.Platforms.Abstractions.IPlatformResolver>().Object, new RecordingEvents().Object,
            NullLogger<GitReadToolFactory>.Instance).Create(Tenant, null, "corr", null).Should().BeNull();
    }

    // ── Re-review of #744: tenants get an allow-list (mediated tools only) ──

    [Test]
    public void A_tenant_is_refused_a_registered_tool_that_is_not_mediated()
    {
        var host = new ToolExecutorRegistry(new[] { Tool("brand_new_tool").Object }, NullLogger<ToolExecutorRegistry>.Instance);

        var tenantSet = Build(new[] { "brand_new_tool", "Read" }, Tenant, "/work/repo", host: host);
        tenantSet.Refused.Should().ContainSingle().Which.Should().Be(
            new RefusedTool("brand_new_tool", "brand_new_tool", HostToolAccess.NotMediated));
        tenantSet.Registry.GetAll().Select(e => e.ToolName).Should().Equal("git_read");

        // With no tenant the tool is not host-local, so it runs.
        Build(new[] { "brand_new_tool" }, tenantId: null, "/work/repo", host: host)
            .Registry.GetAll().Select(e => e.ToolName).Should().Equal("brand_new_tool");
    }

    // ── Re-review of #744: a symlink into the app is the app ──

    [Test]
    public void A_workspace_that_is_a_link_into_the_app_is_refused()
    {
        var root = Directory.CreateTempSubdirectory("tamma-realpath-").FullName;
        try
        {
            var app = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
            var link = Path.Combine(root, "workspace");
            Directory.CreateSymbolicLink(link, app);

            HostToolAccess.Refusal(null, link, new[] { app }).Should().Be(HostToolAccess.WorkspaceRootIsApp);
            HostToolAccess.Refusal(null, Path.Combine(link, "sub"), new[] { app }).Should().Be(HostToolAccess.WorkspaceRootIsApp);
            var elsewhere = Directory.CreateDirectory(Path.Combine(root, "elsewhere")).FullName;
            HostToolAccess.Refusal(null, elsewhere, new[] { app }).Should().BeNull();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class RecordingEvents
    {
        private readonly Mock<Tamma.Data.Repositories.IEventRepository> _mock = new(MockBehavior.Loose);

        public RecordingEvents() =>
            _mock.Setup(r => r.AppendAsync(It.IsAny<Tamma.Data.Entities.DomainEvent>()))
                .Returns((Tamma.Data.Entities.DomainEvent e) => { Appended.Add(e); return Task.FromResult(e); });

        public List<Tamma.Data.Entities.DomainEvent> Appended { get; } = new();
        public Tamma.Data.Repositories.IEventRepository Object => _mock.Object;
    }

    // ── Helpers ───────────────────────────────────────────────────────

    private static AgentToolSet Build(IReadOnlyList<string> names, Guid? tenantId, string? workspaceRoot,
        string? repository = RunRepo, IToolExecutorRegistry? host = null) =>
        AgentToolSet.Build(names, tenantId, "corr", null, repository, host ?? Registry(out _, out _), new FakeRepoRead(),
            workspaceRoot, AppDirs);

    /// <summary>Like <see cref="GitReadToolFactory"/>: no valid repository, no tool.</summary>
    private sealed class FakeRepoRead : IRepoReadToolFactory
    {
        public Mock<IToolExecutor> Executor { get; } = Tool("git_read");
        public List<(Guid, string?)> Created { get; } = new();

        public IToolExecutor? Create(Guid tenantId, string? repository, string correlationId, string? issueId)
        {
            if (Tamma.Api.Services.Orchestrator.Tools.GitReadTool.RepositoryPin.Parse(repository) is null)
            {
                return null;
            }
            Created.Add((tenantId, repository));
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
