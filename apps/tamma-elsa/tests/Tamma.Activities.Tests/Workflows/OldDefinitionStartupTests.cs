using Elsa.Common.Services;
using Elsa.Extensions;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Materializers;
using Elsa.Workflows.Runtime;
using FluentAssertions;
using Medallion.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using NUnit.Framework;
using Tamma.ElsaServer;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// The engine once seeded the JSON workflow <c>tamma-autonomous-mentorship</c>. Its file and some of its
/// activities are gone, but a database keeps the row: the engine must still start.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class OldDefinitionStartupTests
{
    private const string OldId = "tamma-autonomous-mentorship";

    /// <summary>A made-up body: one activity that is gone, one that stays.</summary>
    private const string OldBody = """
        {"type":"Elsa.Sequence","version":1,"id":"root","activities":[
          {"type":"Tamma.AI.ClaudeAnalysisActivity","version":1,"id":"gone","sessionId":{"typeName":"Guid","expression":{"type":"JavaScript","value":"getVariable('sessionId')"}}},
          {"type":"Elsa.WriteLine","version":1,"id":"stays","text":{"typeName":"String","expression":{"type":"Literal","value":"x"}}}]}
        """;

    [Test]
    public async Task ADatabaseWithTheOldMentorshipDefinition_StartsHealthy([Values] bool usableAsActivity)
    {
        var definitions = new MemoryStore<WorkflowDefinition>();
        definitions.Save(new WorkflowDefinition
        {
            Id = "old-row", DefinitionId = OldId, Name = "Old mentorship", Version = 4, IsLatest = true, IsPublished = true,
            MaterializerName = JsonWorkflowMaterializer.MaterializerName, StringData = OldBody, CreatedAt = DateTimeOffset.UtcNow,
            Options = new() { UsableAsActivity = usableAsActivity },
        }, d => d.Id);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(definitions);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime(runtime => runtime.AddWorkflow<MentorshipWorkflow>());
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<Tamma.Activities.AgentDispatch.WaitForAgentRunActivity>();
            elsa.AddActivitiesFrom<Tamma.ElsaServer.BrainCell.DesktopCycleInitActivity>();
        });
        services.AddHealthChecks();
        services.AddHostedService<WorkflowSeeder>();
        await using var engine = services.BuildServiceProvider();

        await ElsaRuntimeHarness.StartAsync(engine);

        var readiness = engine.GetRequiredService<WorkflowSeedReadiness>();
        for (var i = 0; i < 200 && !readiness.IsReady && !readiness.HasFailed; i++) await Task.Delay(50);
        readiness.IsReady.Should().BeTrue();
        (await engine.GetRequiredService<HealthCheckService>().CheckHealthAsync()).Status.Should().Be(HealthStatus.Healthy);

        using var scope = engine.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>();
        (await store.FindAsync(new WorkflowDefinitionFilter { DefinitionId = "mentorship" }))
            .Should().NotBeNull("the current mentorship workflow is there");
        var old = await store.FindAsync(new WorkflowDefinitionFilter { DefinitionId = OldId });
        old.Should().NotBeNull("the row is left alone");
        // Studio opens definitions this way.
        var opened = await scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionService>().MaterializeWorkflowAsync(old!);
        opened.Workflow.Identity.DefinitionId.Should().Be(OldId);

        foreach (var hosted in engine.GetServices<IHostedService>()) await hosted.StopAsync(CancellationToken.None);
    }
}
