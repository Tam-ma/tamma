using Elsa.Extensions;
using Elsa.Mediator;
using Elsa.Mediator.Options;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.FlowRunner;

/// <summary>
/// One in-process Brain cell for one run: Elsa with in-memory stores, the real bridge service,
/// and the given flow version seeded (with the sub-flow versions it pins). No Docker, no
/// database, no network: everything the run touches lives in this process and goes with it.
/// </summary>
public sealed class FlowHost : IAsyncDisposable
{
    public const string TenantId = "runner";
    public const string SeatId = "runner-seat";

    private readonly ServiceProvider _provider;

    private FlowHost(ServiceProvider provider, BrainFlowFile flow, RunScope scope)
    {
        _provider = provider;
        Flow = flow;
        Scope = scope;
    }

    public BrainFlowFile Flow { get; }
    public RunScope Scope { get; }
    public IServiceProvider Services => _provider;

    /// <summary>
    /// Builds a host for <paramref name="flow"/>. Sub-flows it pins come from
    /// <paramref name="library"/> (every version of every other flow the runner can see).
    /// </summary>
    public static async Task<FlowHost> StartAsync(BrainFlowFile flow, IReadOnlyList<BrainFlowFile> library, CancellationToken ct)
    {
        var scope = new RunScope();
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddSingleton(scope);
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        services.Configure<MediatorOptions>(o => o.DefaultPublishingStrategy = NotificationStrategy.Sequential);
        services.AddNotificationHandler<StageObserver>();
        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true,
            Pool = CellPool.Desktop,
            CellId = "flow-runner",
            Key = new byte[32],
            PackVersion = "tamma-flow-runner",
        });
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        var provider = services.BuildServiceProvider();
        try
        {
            await SeedHostAsync(provider, flow, library, ct).ConfigureAwait(false);
        }
        catch
        {
            await StopAsync(provider).ConfigureAwait(false);
            throw;
        }
        return new FlowHost(provider, flow, scope);
    }

    /// <summary>Starts Elsa and seeds the flow with the sub-flow versions it pins.</summary>
    private static async Task SeedHostAsync(ServiceProvider provider, BrainFlowFile flow, IReadOnlyList<BrainFlowFile> library, CancellationToken ct)
    {
        await provider.GetRequiredService<IRegistriesPopulator>().PopulateAsync(ct).ConfigureAwait(false);
        foreach (var hosted in provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>())
            await hosted.StartAsync(ct).ConfigureAwait(false);

        // The flow itself, then the versions it pins (the bridge resolves the pins at start).
        var seeder = new WorkflowSeeder(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IConfiguration>(),
            NullLogger<WorkflowSeeder>.Instance,
            provider.GetRequiredService<BrainCellOptions>(),
            provider.GetRequiredService<WorkflowSeedReadiness>());
        using (var seedScope = provider.CreateScope())
        {
            var sp = seedScope.ServiceProvider;
            async Task SeedAsync(IReadOnlyList<BrainFlowFile> versions) => await seeder.SeedFlowVersionsAsync(
                versions, sp, sp.GetRequiredService<IActivitySerializer>(), sp.GetRequiredService<IWorkflowDefinitionStore>(),
                sp.GetRequiredService<IWorkflowDefinitionPublisher>(), force: false, ct).ConfigureAwait(false);

            await SeedAsync(new[] { flow }).ConfigureAwait(false);
            foreach (var (subId, range) in flow.Subflows)
            {
                var versions = library.Where(f => f.FlowId == subId && range.Matches(f.Version)).OrderBy(f => f.Version).ToList();
                if (versions.Count > 0) await SeedAsync(versions).ConfigureAwait(false);
            }
        }
        provider.GetRequiredService<WorkflowSeedReadiness>().MarkReady();
    }

    /// <summary>How each fan-out child ended, for the fan-in; null while any is unfinished.</summary>
    public async Task<List<InternalChildResult>?> ChildOutcomesAsync(IReadOnlyList<string> childIds, CancellationToken ct)
    {
        using var scope = _provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var results = new List<InternalChildResult>();
        foreach (var id in childIds)
        {
            var child = await store.FindAsync(new WorkflowInstanceFilter { Id = id }, ct).ConfigureAwait(false);
            if (child is not { Status: WorkflowStatus.Finished }) return null;
            var outcome = child.WorkflowState.Output.TryGetValue(DesktopStepMailbox.OutcomeOutput, out var o) ? o?.ToString() : null;
            results.Add(new InternalChildResult
            {
                ElsaInstanceId = id,
                Outcome = outcome switch
                {
                    "completed" => ChildOutcome.Completed,
                    "escalated" => ChildOutcome.Escalated,
                    _ => ChildOutcome.Halted,
                },
            });
        }
        return results;
    }

    public async Task<BrainCellResult<T>> BridgeAsync<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
    {
        using var scope = _provider.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()).ConfigureAwait(false);
    }

    public static InternalCaller Caller()
        => new() { TenantId = TenantId, SeatId = SeatId, SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

    public ValueTask DisposeAsync() => StopAsync(_provider);

    private static async ValueTask StopAsync(ServiceProvider provider)
    {
        foreach (var hosted in provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>().Reverse())
        {
            try { await hosted.StopAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { /* stopping a finished in-memory host: nothing to keep */ }
        }
        await provider.DisposeAsync().ConfigureAwait(false);
    }
}
