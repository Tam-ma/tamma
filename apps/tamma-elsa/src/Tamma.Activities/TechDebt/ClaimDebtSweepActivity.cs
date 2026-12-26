using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Models;
using Medallion.Threading;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;
using Tamma.Core.TechDebt;

namespace Tamma.Activities.TechDebt;

/// <summary>
/// Story 41-11 — one sweep per tenant and repository at a time. Two sweeps of the same repository
/// would both read the same unmarked issues before either marks them, and both start a triage run.
/// This records the sweep's tenant and repository on the run and saves it, under a lock, after
/// checking that no other live sweep (<see cref="MarkingRunHold.LiveRunsAsync"/>)
/// holds them (a waiting sweep counts while a run it waits on is live). <c>Busy</c> when one does: the sweep then ends without reading anything.
/// </summary>
[Activity("Tamma.TechDebt", "Claim Debt Sweep",
    "Make this the only running sweep of its tenant and repository",
    Kind = ActivityKind.Task)]
[FlowNode("Claimed", "Busy")]
public class ClaimDebtSweepActivity : TammaOutcomeActivity
{
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(30);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> LocalLocks = new();

    [Input(Description = "Repository (owner/repo)")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Tenant id")]
    public Input<string> TenantId { get; set; } = default!;

    [Output(Description = "The id of the sweep already running, when Busy")]
    public Output<string> RunningSweepId { get; set; } = default!;

    [JsonConstructor]
    public ClaimDebtSweepActivity() { }

    protected override async Task RunAsync(ActivityExecutionContext context)
    {
        Logger ??= context.GetService<ILogger<ClaimDebtSweepActivity>>();
        var repository = (Repository.GetOrDefault(context) ?? "").Trim();
        var tenant = (TenantId.GetOrDefault(context) ?? "").Trim();
        var wec = context.WorkflowExecutionContext;
        wec.Properties[MarkingRunHold.SweepPropertyKey] = new Dictionary<string, object> { ["tenant"] = tenant, ["repository"] = repository };
        wec.Name = MarkingRunHold.SweepName(tenant, repository);
        var maxWait = MarkingRunHold.MaxWait(context.GetService<Microsoft.Extensions.Configuration.IConfiguration>());

        var store = context.GetRequiredService<IWorkflowInstanceStore>();
        var manager = context.GetRequiredService<IWorkflowInstanceManager>();
        var key = LockName(tenant, repository);
        await using (await AcquireAsync(context.GetService<IDistributedLockProvider>(), key, context.CancellationToken))
        {
            var others = await store.FindManyAsync(new WorkflowInstanceFilter
            {
                DefinitionId = TechDebtTriage.SweepDefinitionId,
                WorkflowStatus = WorkflowStatus.Running,
                // Use Names (exact match / List.Contains) rather than Name (ToLower().Contains),
                // because Elsa 3.11+ persists the just-started Pending row with Name == null before
                // this activity runs, and MemoryWorkflowInstanceStore throws NRE on x.Name!.ToLower().
                Names = new List<string> { MarkingRunHold.SweepName(tenant, repository) },
            }, context.CancellationToken);
            var now = DateTimeOffset.UtcNow;
            var mine = others.Where(o => o.Id != wec.Id
                    && MarkingRunHold.TryReadSweep(o.WorkflowState?.Properties, out var r, out var t)
                    && MarkingRunHold.SameRepository(r, repository) && MarkingRunHold.Same(t, tenant))
                .ToList();
            var live = await MarkingRunHold.LiveRunsAsync(store,
                mine.Select(o => new MarkingRunHold.RunState(o.Id, o.Status, o.SubStatus, o.UpdatedAt)), now, maxWait, context.CancellationToken);
            var running = mine.FirstOrDefault(o => live.Contains(o.Id));
            if (running is not null)
            {
                Logger?.LogInformation("Sweep {Id} for {Repo} ends: sweep {Other} is already running", wec.Id, repository, running.Id);
                RunningSweepId.Set(context, running.Id);
                await context.CompleteActivityWithOutcomesAsync("Busy");
                return;
            }
            // Saved now, so the next sweep to take the lock sees this one.
            await manager.SaveAsync(wec, context.CancellationToken);
        }
        await context.CompleteActivityWithOutcomesAsync("Claimed");
    }

    /// <summary>A lock name safe for any lock provider: a hash of the tenant and repository.</summary>
    internal static string LockName(string tenant, string repository)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{tenant.Trim().ToLowerInvariant()}\n{MarkingRunHold.NormalizeRepository(repository)}"));
        return "tamma-techdebt-sweep-" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    private static async Task<IAsyncDisposable> AcquireAsync(IDistributedLockProvider? distributed, string key, CancellationToken ct)
    {
        if (distributed is not null)
            return await distributed.AcquireLockAsync(key, LockWait, ct).ConfigureAwait(false);
        var local = LocalLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        if (!await local.WaitAsync(LockWait, ct).ConfigureAwait(false))
            throw new TimeoutException($"The sweep lock {key} was not free within {LockWait.TotalSeconds:0}s.");
        return new Release(local);
    }

    private sealed class Release(SemaphoreSlim semaphore) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            semaphore.Release();
            return ValueTask.CompletedTask;
        }
    }
}
