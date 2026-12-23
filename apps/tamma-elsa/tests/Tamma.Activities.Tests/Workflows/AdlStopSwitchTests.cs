using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Options;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Requests;
using Elsa.Workflows.Runtime.Responses;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.LlmCall;
using Tamma.Core.Tracking;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Runs one tick of the real <c>adl-orchestrator</c> up to its cooldown: while the loop is
/// switched off it starts neither a triage nor a cycle, and it stays alive.
/// </summary>
[TestFixture]
public class AdlStopSwitchTests
{
    private const string Tenant = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";

    private static readonly WorkIntakeResult OnlyUntriaged = new([], UntriagedCount: 2);

    private static readonly WorkIntakeResult OneReadyIssue = new(
        [new WorkItem { Type = "issue", Number = 7, Title = "Made-up issue" }]);

    [Test]
    public async Task SwitchedOn_UntriagedIssues_StartATriage()
    {
        var (dispatched, _) = await TickAsync(OnlyUntriaged, stopped: false);

        dispatched.Should().Equal("issue-triage");
    }

    [Test]
    public async Task SwitchedOn_AReadyIssue_StartsACycle()
    {
        var (dispatched, _) = await TickAsync(OneReadyIssue, stopped: false);

        dispatched.Should().Equal("single-issue-cycle");
    }

    [TestCase(true, TestName = "Stopped_UntriagedIssues_StartNothing")]
    [TestCase(false, TestName = "Stopped_AReadyIssue_StartsNothing")]
    public async Task Stopped_StartsNothing(bool untriaged)
    {
        var (dispatched, status) = await TickAsync(untriaged ? OnlyUntriaged : OneReadyIssue, stopped: true);

        dispatched.Should().BeEmpty();
        status.Should().Be(WorkflowSubStatus.Suspended,
            "the loop waits for its cooldown and checks the switch again");
    }

    [Test]
    public async Task TheConfigsEmergencyStop_CoversTriageToo()
    {
        var (dispatched, _) = await TickAsync(OnlyUntriaged, stopped: false, emergencyStop: true);

        dispatched.Should().BeEmpty();
    }

    private static async Task<(List<string> Dispatched, WorkflowSubStatus Status)> TickAsync(
        WorkIntakeResult intake, bool stopped, bool emergencyStop = false)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tamma:ApiUrl"] = "http://tamma.test",
            [ConfigAdlStopSwitch.StoppedKey] = stopped ? "true" : "false",
        }).Build();

        var instances = new Mock<IWorkflowInstanceStore>();
        instances.Setup(s => s.FindManyAsync(It.IsAny<WorkflowInstanceFilter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<WorkflowInstance>());

        var definitions = new Mock<IWorkflowDefinitionService>();
        definitions.Setup(d => d.FindWorkflowDefinitionAsync(
                It.IsAny<string>(), It.IsAny<Elsa.Common.Models.VersionOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, Elsa.Common.Models.VersionOptions _, CancellationToken _) =>
                new WorkflowDefinition { Id = id, DefinitionId = id });

        var dispatched = new List<string>();
        var dispatcher = new Mock<IWorkflowDispatcher>();
        dispatcher.Setup(d => d.DispatchAsync(
                It.IsAny<DispatchWorkflowDefinitionRequest>(), It.IsAny<DispatchWorkflowOptions?>(), It.IsAny<CancellationToken>()))
            .Callback((DispatchWorkflowDefinitionRequest r, DispatchWorkflowOptions? _, CancellationToken _) =>
                dispatched.Add(r.DefinitionVersionId))
            .ReturnsAsync(new DispatchWorkflowResponse(Fault: null));

        var settings = new Mock<IRunSettingsClient>();
        settings.Setup(s => s.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(RunSettingsResult.Ok(RunSettings.Default));

        var source = new Mock<IWorkIntakeSource>();
        source.SetupGet(s => s.Kind).Returns(WorkIntakeSourceKind.PlatformIssue);
        source.Setup(s => s.FetchAsync(It.IsAny<WorkIntakeQuery>(), It.IsAny<CancellationToken>())).ReturnsAsync(intake);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElsa(elsa => elsa.AddActivitiesFrom<CheckStopSwitchActivity>());
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(instances.Object);
        services.AddSingleton(definitions.Object);
        services.AddSingleton(dispatcher.Object);
        services.AddSingleton(settings.Object);
        services.AddSingleton(new TammaApiClient(
            new HttpClient(new WithinBudget()), NullLogger<TammaApiClient>.Instance, configuration));
        services.AddSingleton(new WorkIntakeSourceRegistry([source.Object]));

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var runner = scope.ServiceProvider.GetRequiredService<IWorkflowRunner>();

        var emergency = emergencyStop ? "true" : "false";
        var result = await runner.RunAsync(
            new AdlOrchestratorWorkflow(),
            new RunWorkflowOptions
            {
                Input = new Dictionary<string, object>
                {
                    ["tenantId"] = Tenant,
                    ["configJson"] = $$$"""{"repository":"acme/widgets","cooldownSeconds":60,"limits":{"emergencyStop":{{{emergency}}}}}""",
                },
            },
            CancellationToken.None);

        result.WorkflowState.Incidents.Should().BeEmpty();
        return (dispatched, result.WorkflowState.SubStatus);
    }

    /// <summary>Answers the spend and token-quota checks with "within the limits".</summary>
    private sealed class WithinBudget : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.AbsolutePath.Contains("/quota/", StringComparison.Ordinal)
                    ? """{"allowed":true,"which_quota":"platform_tokens","limit":1000,"used":1,"reset_at":"2026-07-01T00:00:00Z","http_status":0}"""
                    : """{"spent":0,"limit":0,"remaining":0,"percentUsed":0}"""),
            });
    }
}
