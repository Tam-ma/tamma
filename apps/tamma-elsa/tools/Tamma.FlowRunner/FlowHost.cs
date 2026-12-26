using Elsa.Extensions;
using Elsa.Mediator;
using Elsa.Mediator.Options;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Messages;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;
using Tamma.ElsaServer.Endpoints;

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
    public BrainCellOptions Options => _provider.GetRequiredService<BrainCellOptions>();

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
        var pool = flow.RunsIn(CellPool.Desktop) ? CellPool.Desktop : CellPool.Saas;
        services.AddSingleton<ICellCapabilityPolicy>(
            pool == CellPool.Desktop ? CellCapabilityPolicy.Desktop : CellCapabilityPolicy.Saas);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddSingleton(scope);
        services.AddSingleton<Elsa.Common.Services.MemoryStore<Elsa.KeyValues.Entities.SerializedKeyValuePair>>();
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.UseScheduling();
            elsa.Configure<Elsa.KeyValues.Features.KeyValueFeature>();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        services.Configure<MediatorOptions>(o => o.DefaultPublishingStrategy = NotificationStrategy.Sequential);
        services.AddNotificationHandler<StageObserver>();
        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true,
            Pool = pool,
            CellId = "flow-runner",
            Key = new byte[32],
            PackVersion = "tamma-flow-runner",
            EnableFullV3 = true, // a run is full v3 only when its start also declares the capability
        });
        services.AddBrainFlowState(new BrainFlowStoreOptions());
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddSingleton<ISeatErasureStore, InMemorySeatErasureStore>();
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
        var state = provider.GetRequiredService<BrainFlowStoreState>();
        var files = FilesOf(flow, library, new[] { flow });
        await seeder.SeedLocalFlowsAsync(files, state, ct, StandInsFor(files)).ConfigureAwait(false);
        // As in a live cell: an offered flow that cannot run is not offered, and this run goes on without it.
        foreach (var (id, pin) in BrainFlowSubflows.NextFlowsOf(flow))
        {
            if (library.FirstOrDefault(f => f.FlowId == id && f.Version == pin && f.FlowId != flow.FlowId) is not { } offered) continue;
            var more = FilesOf(flow, library, files.Append(offered));
            using (var scope = provider.CreateScope())
                if (more.Except(files).Any(f => BrainFlowValidator.Validate(f, scope.ServiceProvider).Count > 0)) continue;
            try
            {
                await seeder.SeedLocalFlowsAsync(more, state, ct, StandInsFor(more)).ConfigureAwait(false);
                files = more;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                await seeder.SeedLocalFlowsAsync(files, state, ct, StandInsFor(files)).ConfigureAwait(false);
            }
        }
        provider.GetRequiredService<WorkflowSeedReadiness>().MarkReady();
    }

    /// <summary>The runner has no prompt store: each prompt the flows name gets a line that says so.</summary>
    private static Dictionary<string, string> StandInsFor(IEnumerable<BrainFlowFile> files)
        => files.SelectMany(f => BrainPrompts.NamesIn(CatalogFlowPolicy.EffectiveSpecOf(f))).Distinct()
            .ToDictionary(name => name, name => $"---\n---\nStand-in for the prompt {name}.");

    /// <summary>These versions and every one a run of them may start: the pinned one of a <c>sub_flow</c>, else all in the declared range.</summary>
    private static List<BrainFlowFile> FilesOf(BrainFlowFile flow, IReadOnlyList<BrainFlowFile> library, IEnumerable<BrainFlowFile> from)
    {
        var files = from.DistinctBy(f => f.Key).ToList();
        for (var i = 0; i < files.Count; i++)
            foreach (var (id, range) in files[i].Subflows)
            {
                if (BrainFlowSubflows.IsOnlyOffered(files[i], id)) continue;
                var pin = BrainFlowSubflows.PinOf(files[i], id);
                files.AddRange(library.Where(f => f.FlowId == id && f.FlowId != flow.FlowId
                    && (pin is { } exact ? f.Version == exact : range.Matches(f.Version)) && files.All(have => have.Key != f.Key)).ToList());
            }
        return files;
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

    /// <summary>
    /// Fires the deadline timer of a question to the person, as Elsa's scheduler does in a live cell.
    /// False when the wait has no deadline: it never expires.
    /// </summary>
    public async Task<bool> ExpireWaitAsync(string instanceId, string bookmarkToken, CancellationToken ct)
    {
        using var scope = _provider.CreateScope();
        var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId, ct).ConfigureAwait(false);
        var bookmarks = (await client.ExportStateAsync(ct).ConfigureAwait(false)).Bookmarks;
        var wait = bookmarks.Single(b => b.Id == bookmarkToken);
        // The wait activity holds two bookmarks: the answer's, and the timer's when there is a deadline.
        if (bookmarks.SingleOrDefault(b => b.ActivityInstanceId == wait.ActivityInstanceId && b.Id != wait.Id) is not { } timer) return false;
        await client.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = timer.Id }, ct).ConfigureAwait(false);
        return true;
    }

    public async Task<BrainCellResult<T>> BridgeAsync<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
    {
        using var scope = _provider.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()).ConfigureAwait(false);
    }

    public static InternalCaller Caller(CellPool pool = CellPool.Desktop)
        => new() { TenantId = TenantId, SeatId = SeatId, SeatTier = SeatTier.Pro, Pool = pool };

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
