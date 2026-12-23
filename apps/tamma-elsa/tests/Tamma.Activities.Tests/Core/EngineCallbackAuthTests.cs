using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.Context;
using Tamma.Activities.LlmCall;

namespace Tamma.Activities.Tests.Core;

/// <summary>
/// The engine's calls to the API carry its service key and the run's organization. The HTTP clients are
/// registered as <c>Tamma.ElsaServer</c> registers them; only the network is replaced.
/// </summary>
[TestFixture]
public sealed class EngineCallbackAuthTests
{
    private const string Token = "made-up-token";
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Project = Guid.NewGuid();

    private Network _network = null!;
    private ServiceProvider _services = null!;

    [SetUp]
    public void SetUp()
    {
        _network = new Network();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Engine:CallbackUrl"] = "http://api.test", ["Tamma:ApiToken"] = Token,
        }).Build());
        services.AddElsa(elsa => elsa.AddActivity<StoreFindingsActivity>().AddActivity<StoreRoleFindingActivity>()
            .AddActivity<ReportCycleResultActivity>().AddActivity<UpdateWorkItemStatusActivity>().AddActivity<ReadRepoConventionsActivity>());
        services.AddTransient<TammaEngineAuthHandler>();
        services.AddHttpClient("tamma-engine").AddHttpMessageHandler<TammaEngineAuthHandler>();
        services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => _network).SetHandlerLifetime(Timeout.InfiniteTimeSpan));
        _services = services.BuildServiceProvider();
    }

    [TearDown]
    public async Task TearDown()
    {
        await _services.DisposeAsync();
        _network.Dispose();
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
            Repository = new("acme/shop"), TenantId = new(Tenant.ToString()), Conventions = new(new Variable<string>()),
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

    [Test]
    public void No_engine_call_uses_a_client_without_the_service_key()
    {
        var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src", "Tamma.Activities")))
            root = root.Parent;

        Directory.EnumerateFiles(Path.Combine(root!.FullName, "src", "Tamma.Activities"), "*.cs", SearchOption.AllDirectories)
            .Where(file => File.ReadLines(file).Any(line => line.Contains(".CreateClient()") && !line.TrimStart().StartsWith("//")))
            .Should().BeEmpty("a call to the API goes through EngineApiClient");
    }

    private sealed class OneActivity(IActivity activity) : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            // As the product's workflows keep it.
            builder.WithVariable<string>("TenantId", Tenant.ToString());
            builder.Root = new Sequence { Activities = { activity } };
        }
    }

    /// <summary>Answers like the API, and keeps what each request carried.</summary>
    private sealed class Network : HttpMessageHandler
    {
        public ConcurrentQueue<(string Path, string? Authorization, string? Tenant)> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Enqueue((path, request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("X-Tenant-Id", out var tenant) ? string.Join(",", tenant) : null));
            var project = $$"""{"id":"{{Project}}","key":"TAM","automationMode":"auto"}""";
            var body = path switch
            {
                "/api/projects" => $"[{project}]",
                "/api/work-items" => """{"items":[]}""",
                _ when path.StartsWith("/api/projects/") => project,
                _ when path.StartsWith("/api/work-items/") => $$"""{"id":"{{Guid.NewGuid()}}","projectId":"{{Project}}","status":"ready","version":1}""",
                _ => """{"contextIds":["ctx:7:developer"]}""",
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
