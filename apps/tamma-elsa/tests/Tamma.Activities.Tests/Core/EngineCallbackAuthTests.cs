using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.Context;
using Tamma.Activities.Core;
using Tamma.Activities.LlmCall;

namespace Tamma.Activities.Tests.Core;

/// <summary>
/// The engine's calls to the API carry its service key and the run's organization. The HTTP clients are
/// registered as <c>Tamma.ElsaServer</c> registers them; only the network behind the signed client is replaced,
/// and any other client gets no answer.
/// </summary>
[TestFixture]
public sealed class EngineCallbackAuthTests
{
    private const string Token = "made-up-token";
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Project = Guid.NewGuid();

    private Network _network = null!;
    private Logs _logs = null!;
    private ServiceProvider _services = null!;

    [SetUp]
    public void SetUp()
    {
        _network = new Network();
        _logs = new Logs();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(_logs));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Engine:CallbackUrl"] = "http://api.test", ["Tamma:ApiToken"] = Token,
        }).Build());
        services.AddElsa(elsa => elsa.AddActivity<StoreFindingsActivity>().AddActivity<StoreRoleFindingActivity>()
            .AddActivity<ReportCycleResultActivity>().AddActivity<SelectWorkItemActivity>().AddActivity<UpdateWorkItemStatusActivity>().AddActivity<ReadRepoConventionsActivity>());
        services.AddEngineApiClient().SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.PostConfigure<HttpClientFactoryOptions>(EngineApiClient.Name, options => options.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = _network));
        services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => new NoAnswer()));
        _services = services.BuildServiceProvider();
    }

    [TearDown]
    public async Task TearDown()
    {
        await _services.DisposeAsync();
        _network.Dispose();
        _logs.Dispose();
    }

    private static IEnumerable<TestCaseData> Callbacks()
    {
        yield return Case("store-context (all roles)", "/api/engine/store-context", () => new StoreFindingsActivity
        {
            Repository = new("acme/shop"), IssueNumber = new(7), DevFindingsJson = new("{}"), QAFindingsJson = new("{}"),
            SecurityFindingsJson = new("{}"), DevOpsFindingsJson = new("{}"), ArchitectFindingsJson = new("{}"),
            ContextIdsJson = new(new Variable<string>()),
        });
        yield return Case("store-context (one role)", "/api/engine/store-context", () => new StoreRoleFindingActivity
        {
            Repository = new("acme/shop"), IssueNumber = new(7), Role = new("developer"), FindingsJson = new("{}"), ContextId = new(new Variable<string>()),
        });
        yield return Case("cycle-result", "/api/engine/cycle-result", () => new ReportCycleResultActivity { Reason = new("success"), IssueNumber = new(7) });
        yield return Case("work item status", "/api/work-items/by-key/TAM-1", () => new UpdateWorkItemStatusActivity
        {
            WorkItemKey = new("TAM-1"), TargetStatus = new("in_progress"), Updated = new(new Variable<bool>()), NoOp = new(new Variable<bool>()),
            ErrorCode = new(new Variable<string?>()), Error = new(new Variable<string?>()),
        });
        yield return Case("repo-config", "/api/engine/repo-config", () => new ReadRepoConventionsActivity
        {
            Repository = new("acme/shop"), Conventions = new(new Variable<string>()),
            ReleaseConfigJson = new(new Variable<string>()), ObservabilityConfigJson = new(new Variable<string>()),
        });

        static TestCaseData Case(string name, string path, Func<IActivity> activity) => new TestCaseData(path, activity).SetName($"The_callback_is_signed_and_names_the_organization({name})");
    }

    [TestCaseSource(nameof(Callbacks))]
    public async Task The_callback_is_signed_and_names_the_organization(string path, Func<IActivity> activity)
    {
        using var scope = _services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IWorkflowRunner>().RunAsync(new OneActivity(activity()));

        _network.Requests.Should().NotBeEmpty().And.Contain(r => r.Path == path);
        _network.Requests.Should().OnlyContain(r => r.Authorization == $"Bearer {Token}" && r.Tenant == Tenant.ToString());
    }

    [Test]
    public async Task Tracker_intake_is_signed_and_names_the_organization([Values] bool oneProject)
    {
        var source = new TrackerIntakeSource(_services.GetRequiredService<IHttpClientFactory>(), _services.GetRequiredService<IConfiguration>(), null);

        var result = await source.FetchAsync(new WorkIntakeQuery("acme/shop", [], [], "bot", oneProject ? Project : null, TenantId: Tenant.ToString()));

        result.Failed.Should().BeFalse(result.Error);
        _network.Requests.Select(r => r.Path).Should().Equal(oneProject ? $"/api/projects/{Project:D}" : "/api/projects", "/api/work-items");
        _network.Requests.Should().OnlyContain(r => r.Authorization == $"Bearer {Token}" && r.Tenant == Tenant.ToString());
    }

    private static IEnumerable<TestCaseData> TenantInputs()
    {
        foreach (var (input, warns) in new[] { (Guid.NewGuid().ToString(), true), ("not-a-guid", true), (Guid.Empty.ToString(), true), (Tenant.ToString("N").ToUpperInvariant(), false), ("", false) })
        {
            yield return new TestCaseData(input, warns, (Func<IActivity>)(() => new UpdateWorkItemStatusActivity
            {
                WorkItemKey = new("TAM-1"), TargetStatus = new("in_progress"), TenantId = new(input), Updated = new(new Variable<bool>()), NoOp = new(new Variable<bool>()),
                ErrorCode = new(new Variable<string?>()), Error = new(new Variable<string?>()),
            })).SetName($"The_runs_organization_wins_over_the_input(work item status, {Kind(input)})");
            yield return new TestCaseData(input, warns, (Func<IActivity>)(() => new ReadRepoConventionsActivity
            {
                Repository = new("acme/shop"), TenantId = new(input), Conventions = new(new Variable<string>()),
                ReleaseConfigJson = new(new Variable<string>()), ObservabilityConfigJson = new(new Variable<string>()),
            })).SetName($"The_runs_organization_wins_over_the_input(repo-config, {Kind(input)})");
            yield return new TestCaseData(input, warns, (Func<IActivity>)(() => Select(input)))
                .SetName($"The_runs_organization_wins_over_the_input(select, {Kind(input)})");
        }

        static string Kind(string input) => !Guid.TryParse(input, out var id) ? input.Length == 0 ? "empty" : "no id" : id == Guid.Empty ? "zero id" : id == Tenant ? "the same" : "another";
    }

    private static SelectWorkItemActivity Select(string? tenant) => new()
    {
        Repository = new("acme/shop"), TenantId = new(tenant),
    };

    [TestCaseSource(nameof(TenantInputs))]
    public async Task The_runs_organization_wins_over_the_input(string input, bool warns, Func<IActivity> activity)
    {
        using var scope = _services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IWorkflowRunner>().RunAsync(new OneActivity(activity()));

        _network.Requests.Should().NotBeEmpty().And.OnlyContain(r => r.Tenant == Tenant.ToString());
        var warnings = _logs.Lines.Where(l => l.Contains("is not the run's organization")).ToList();
        warnings.Should().HaveCount(warns ? 1 : 0);
        if (warns) warnings.Should().NotContain(l => l.Contains(input) || l.Contains(Tenant.ToString()));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Without_an_organization_of_its_own_a_run_uses_the_input_when_it_is_an_id(bool isId)
    {
        using var scope = _services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IWorkflowRunner>().RunAsync(new OneActivity(new ReadRepoConventionsActivity
        {
            Repository = new("acme/shop"), TenantId = new(isId ? Tenant.ToString() : "not-a-guid"), Conventions = new(new Variable<string>()),
            ReleaseConfigJson = new(new Variable<string>()), ObservabilityConfigJson = new(new Variable<string>()),
        }, ofTenant: false));

        _network.Requests.Should().ContainSingle().Which.Tenant.Should().Be(isId ? Tenant.ToString() : null);
    }

    [Test]
    public async Task The_cycle_result_names_the_runs_repository()
    {
        using var scope = _services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IWorkflowRunner>().RunAsync(new OneActivity(new ReportCycleResultActivity { Reason = new("success"), IssueNumber = new(7) }));

        var body = _network.Requests.Should().ContainSingle(r => r.Path == "/api/engine/cycle-result").Subject.Body;
        System.Text.Json.JsonDocument.Parse(body!).RootElement.GetProperty("repository").GetString().Should().Be("acme/shop");
    }

    [Test]
    public async Task The_organization_is_sent_once_when_the_client_already_names_one()
    {
        _services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<HttpClientFactoryOptions>>().Get(EngineApiClient.Name)
            .HttpClientActions.Add(client => client.DefaultRequestHeaders.Add("X-Tenant-Id", Guid.NewGuid().ToString()));

        using var response = await EngineApiClient.ForTenant(_services.GetRequiredService<IHttpClientFactory>(), Tenant.ToString()).GetAsync("http://api.test/a");

        _network.Requests.Should().ContainSingle().Which.Tenant.Should().Be(Tenant.ToString());
    }

    [TestCase("http://api.test/a", true)]
    [TestCase("http://API.test:80/a", true)]
    [TestCase("https://api.test/a", false)]
    [TestCase("http://api.test:8080/a", false)]
    [TestCase("http://api.test.example/secret-path", false)]
    public async Task The_service_key_goes_only_to_a_configured_address(string address, bool signed)
    {
        using var response = await _services.GetRequiredService<IHttpClientFactory>().CreateClient(EngineApiClient.Name).GetAsync(address);

        _network.Requests.Should().ContainSingle().Which.Authorization.Should().Be(signed ? $"Bearer {Token}" : null);
        var errors = _logs.Lines.Where(l => l.StartsWith("Error") && l.Contains("service key was not sent")).ToList();
        errors.Should().HaveCount(signed ? 0 : 1);
        if (!signed) errors[0].Should().Contain(new Uri(address).Host).And.NotContain(new Uri(address).AbsolutePath + " ").And.NotContain("secret-path").And.NotContain(Token);
    }

    [Test]
    public async Task A_redirect_is_not_followed()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var root = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var asked = new ConcurrentQueue<string>();
        using var stop = new CancellationTokenSource();
        var server = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var connection = await listener.AcceptTcpClientAsync(stop.Token);
                await using var stream = connection.GetStream();
                using var reader = new StreamReader(stream, leaveOpen: true);
                asked.Enqueue(await reader.ReadLineAsync(stop.Token) ?? "");
                while (await reader.ReadLineAsync(stop.Token) is { Length: > 0 }) { }
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 302 Found\r\nLocation: {root}/elsewhere\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), stop.Token);
            }
        });
        var services = new ServiceCollection();
        services.AddLogging().AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:ApiUrl"] = root, ["Tamma:ApiToken"] = Token }).Build());
        services.AddEngineApiClient();
        await using var provider = services.BuildServiceProvider();

        using var response = await EngineApiClient.ForTenant(provider.GetRequiredService<IHttpClientFactory>(), null).GetAsync($"{root}/first");

        response.StatusCode.Should().Be(HttpStatusCode.Found);
        asked.Should().Equal("GET /first HTTP/1.1");
        await stop.CancelAsync();
        await server.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    /// <summary>The clients whose calls carry a key: the engine's own, and the ones that set it on each request.</summary>
    private static readonly HashSet<string> SignedClients =
    [
        "\"tamma-engine\"", "EngineApiClient.Name", "Name", "nameof(HttpDeployHistoryReader)", "nameof(HttpTaskLoopReEntryService)",
        "nameof(HttpEventWindowReader)", "nameof(HttpLifecycleReEntryService)", "nameof(HttpStatusAnswerPorts)",
        // The intelligence sidecar, with its own service token.
        "HttpClientName",
    ];

    [Test]
    public void No_engine_call_uses_a_client_without_the_service_key()
    {
        var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src", "Tamma.Activities")))
            root = root.Parent;

        var unsigned = new[] { "Tamma.Activities", "Tamma.ElsaServer" }
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(root!.FullName, "src", project), "*.cs", SearchOption.AllDirectories))
            .Where(file => !file.Split(Path.DirectorySeparatorChar).Contains("obj"))
            .SelectMany(file =>
            {
                var code = string.Join('\n', File.ReadLines(file).Where(line => !line.TrimStart().StartsWith("//")));
                return Regex.Matches(code, @"\.CreateClient\(\s*([^()]*(?:\([^()]*\))?)\s*\)").Select(m => m.Groups[1].Value.Trim()).Where(name => !SignedClients.Contains(name))
                    .Concat(Regex.Matches(code, @"\bnew (?:[\w.]+\.)?HttpClient\s*[({]").Select(_ => "new HttpClient"))
                    .Select(client => $"{Path.GetFileNameWithoutExtension(file)}: {client}");
            });

        // The one exception. It goes when the activity does (#844).
        unsigned.Except(["UpdateCodeIndexActivity: \"kb-index\"", "UpdateCodeIndexActivity: new HttpClient"])
            .Should().BeEmpty("a call to the API goes through EngineApiClient");
    }

    private sealed class OneActivity(IActivity activity, bool ofTenant = true) : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            // As the product's workflows keep it.
            if (ofTenant) builder.WithVariable<string>("TenantId", Tenant.ToString());
            builder.WithVariable<string>("Repository", "acme/shop");
            builder.Root = new Sequence { Activities = { activity } };
        }
    }

    /// <summary>Answers like the API, and keeps what each request carried.</summary>
    private sealed class Network : HttpMessageHandler
    {
        public ConcurrentQueue<(string Path, string? Authorization, string? Tenant, string? Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Enqueue((path, request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("X-Tenant-Id", out var tenant) ? string.Join(",", tenant) : null,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
            var project = $$"""{"id":"{{Project}}","key":"TAM","automationMode":"auto"}""";
            var body = path switch
            {
                "/api/projects" => $"[{project}]",
                "/api/work-items" => """{"items":[]}""",
                _ when path.StartsWith("/api/projects/") => project,
                _ when path.StartsWith("/api/work-items/") => $$"""{"id":"{{Guid.NewGuid()}}","projectId":"{{Project}}","status":"ready","version":1}""",
                _ => """{"contextIds":["ctx:7:developer"]}""",
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class NoAnswer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException("Only the engine's own client gets an answer here.");
    }

    private sealed class Logs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue($"{logLevel}: {formatter(state, exception)}");
        public void Dispose() { }
    }
}
