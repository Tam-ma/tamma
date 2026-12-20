using Elsa.Extensions;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management;
using Elsa.Workflows.Runtime;
using Microsoft.Extensions.Configuration;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.ElsaServer.BrainFlows;

/// <summary>
/// Turns a Brain flow definition file into an Elsa <see cref="Workflow"/> with Elsa's own
/// <see cref="IWorkflowSerializer"/>, so a file means exactly what Elsa Studio means by it.
/// </summary>
public static class BrainFlowLoader
{
    private static readonly SemaphoreSlim s_gate = new(1, 1);
    private static IServiceProvider? s_private;

    /// <summary>Materializes <paramref name="file"/> with the host's Elsa services.</summary>
    public static Workflow Load(BrainFlowFile file, IServiceProvider services)
        => services.GetRequiredService<IWorkflowSerializer>().Deserialize(file.Json);

    /// <summary>
    /// Materializes <paramref name="file"/> without a host (the code-first adapters, which a bare
    /// <c>IWorkflowBuilder</c> builds): uses a private, minimal Elsa container that knows the
    /// Tamma activities. Built once per process.
    /// </summary>
    public static Workflow Load(BrainFlowFile file) => Load(file, PrivateServices());

    /// <summary>The services <see cref="Load(BrainFlowFile)"/> uses (also handy to tools that have no host).</summary>
    public static IServiceProvider PrivateServices()
    {
        if (s_private is { } ready) return ready;
        s_gate.Wait();
        try
        {
            if (s_private is { } built) return built;
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddElsa(elsa =>
            {
                elsa.UseWorkflowManagement();
                elsa.UseWorkflowRuntime();
                elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
                elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
            });
            var provider = services.BuildServiceProvider();
            Task.Run(() => provider.GetRequiredService<IRegistriesPopulator>().PopulateAsync(CancellationToken.None))
                .GetAwaiter().GetResult();
            s_private = provider;
            return provider;
        }
        finally
        {
            s_gate.Release();
        }
    }
}
