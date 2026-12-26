using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;
using Tamma.ElsaServer.Endpoints;
using Tamma.FlowRunner.Tests;

namespace Tamma.Activities.Tests.BrainCell.BrainFlows;

/// <summary>
/// Gives a test cell the made-up <see cref="SampleFlows"/>, seeded by the real seeder: the real
/// policies and bridge on one plain loop, with nothing taken from a flow a cell runs in production.
/// </summary>
internal static class SampleFlowCell
{
    private static readonly Lazy<IReadOnlyList<BrainFlowFile>> s_flows = new(() => BrainFlowCatalog.LoadDirectory(SampleFlows.Folder));

    public static IReadOnlyList<BrainFlowFile> Flows => s_flows.Value;

    public static BrainFlowFile Flow(string flowId) => Flows.Single(f => f.FlowId == flowId);

    /// <summary>What the bridge needs to know its flows.</summary>
    public static IServiceCollection AddSampleFlows(this IServiceCollection services)
    {
        services.TryAddSingleton<ISeatErasureStore, InMemorySeatErasureStore>();
        return services.AddBrainFlowState(new BrainFlowStoreOptions());
    }

    /// <summary>Seeds <paramref name="flows"/> (default: the sample flows) as the set new runs start on.</summary>
    public static async Task SeedAsync(IServiceProvider cell, params BrainFlowFile[] flows)
    {
        await new WorkflowSeeder(
                cell.GetRequiredService<IServiceScopeFactory>(),
                new ConfigurationBuilder().Build(),
                NullLogger<WorkflowSeeder>.Instance,
                cell.GetRequiredService<BrainCellOptions>())
            .SeedLocalFlowsAsync(SampleSubFlows.WithEngines(flows.Length == 0 ? Flows : flows), cell.GetRequiredService<BrainFlowStoreState>())
            .ConfigureAwait(false);
        cell.GetService<WorkflowSeedReadiness>()?.MarkReady();
    }
}
