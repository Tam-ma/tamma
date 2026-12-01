using System.Collections.Immutable;
using Elsa.Workflows;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Matches;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.Runtime.Options;
using Elsa.Workflows.Runtime.Parameters;
using Elsa.Workflows.Runtime.Params;
using Elsa.Workflows.Runtime.Requests;
using Elsa.Workflows.Runtime.Results;
using Elsa.Workflows.State;
using Medallion.Threading;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Re-entrancy-aware workflow instance locking helper shared across:
/// <list type="bullet">
///   <item><see cref="DistributedLockingWorkflowRuntime"/> / <see cref="DistributedLockingWorkflowClient"/>
///     (every <see cref="IWorkflowClient"/> resume/cancel, including Elsa's <c>DelayFor</c> timer
///     <c>ResumeWorkflowTask</c>).</item>
///   <item><see cref="ElsaBrainCellBridgeService"/> (load → validate → resume → export).</item>
///   <item>Elsa's built-in <c>WorkflowResumer</c> (which uses the same <c>workflow-instance:{id}</c> lock key).</item>
/// </list>
///
/// <para>Uses <see cref="RunAsync{T}"/> so the <see cref="AsyncLocal{T}"/> re-entrancy set flows
/// downward into nested calls (e.g. <see cref="ElsaBrainCellBridgeService"/> calling
/// <see cref="IWorkflowClient.RunInstanceAsync"/>) without losing <see cref="ExecutionContext"/>
/// across an <c>async</c> return, while any competing request, firing timer, or peer cell blocks
/// on the shared distributed lock.</para>
/// </summary>
public static class WorkflowInstanceLock
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private static readonly AsyncLocal<ImmutableHashSet<string>?> HeldLocks = new();

    /// <summary>Canonical lock name matching Elsa's <c>WorkflowResumer</c> convention.</summary>
    public static string KeyForInstance(string workflowInstanceId) => $"workflow-instance:{workflowInstanceId}";

    public static async Task<T> RunAsync<T>(
        IDistributedLockProvider? distributedLocks,
        BrainCellInstanceLocks? localLocks,
        string lockKey,
        TimeSpan timeout,
        CancellationToken ct,
        Func<Task<T>> action)
    {
        var current = HeldLocks.Value ?? ImmutableHashSet<string>.Empty;
        if (current.Contains(lockKey))
            return await action().ConfigureAwait(false);

        IAsyncDisposable? handle = null;
        if (distributedLocks is not null)
        {
            handle = await distributedLocks.AcquireLockAsync(lockKey, timeout, ct).ConfigureAwait(false);
        }
        else if (localLocks is not null)
        {
            var local = await localLocks.AcquireAsync(lockKey, ct).ConfigureAwait(false);
            handle = new SyncToAsyncDisposable(local);
        }

        var previous = HeldLocks.Value;
        HeldLocks.Value = current.Add(lockKey);
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            HeldLocks.Value = previous;
            if (handle is not null)
                await handle.DisposeAsync().ConfigureAwait(false);
        }
    }

    public static Task RunAsync(
        IDistributedLockProvider? distributedLocks,
        BrainCellInstanceLocks? localLocks,
        string lockKey,
        TimeSpan timeout,
        CancellationToken ct,
        Func<Task> action)
        => RunAsync(distributedLocks, localLocks, lockKey, timeout, ct, async () =>
        {
            await action().ConfigureAwait(false);
            return true;
        });

    private sealed class SyncToAsyncDisposable(IDisposable inner) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            inner.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// Decorates Elsa's <see cref="IWorkflowRuntime"/> so every <see cref="IWorkflowClient"/>
/// execution/resume/cancel — including Elsa's <c>DelayFor</c> timer (<c>ResumeWorkflowTask</c>)
/// — acquires the shared PostgreSQL advisory lock <c>workflow-instance:{id}</c> and verifies the
/// target bookmark is still present on the post-lock <see cref="WorkflowState"/> before resuming.
///
/// <para>This closes the cross-cell race between a <c>DelayFor</c> timer firing on one cell and
/// a <c>/respond</c> (or duplicate timer after restart) running on another cell sharing the same
/// pool Postgres database.</para>
/// </summary>
#pragma warning disable CS0618 // Forwarding obsolete IWorkflowRuntime members to inner runtime
public sealed class DistributedLockingWorkflowRuntime : IWorkflowRuntime
{
    private readonly IWorkflowRuntime _inner;
    private readonly IDistributedLockProvider? _distributedLocks;
    private readonly BrainCellInstanceLocks? _localLocks;
    private readonly TimeSpan _lockTimeout;

    public DistributedLockingWorkflowRuntime(
        IWorkflowRuntime inner,
        IDistributedLockProvider? distributedLocks,
        BrainCellInstanceLocks? localLocks = null,
        TimeSpan? lockTimeout = null)
    {
        _inner = inner;
        _distributedLocks = distributedLocks;
        _localLocks = localLocks;
        _lockTimeout = lockTimeout ?? WorkflowInstanceLock.DefaultTimeout;
    }

    public async ValueTask<IWorkflowClient> CreateClientAsync(CancellationToken cancellationToken = default)
        => Wrap(await _inner.CreateClientAsync(cancellationToken).ConfigureAwait(false));

    public async ValueTask<IWorkflowClient> CreateClientAsync(string? workflowInstanceId, CancellationToken cancellationToken = default)
        => Wrap(await _inner.CreateClientAsync(workflowInstanceId, cancellationToken).ConfigureAwait(false));

    private IWorkflowClient Wrap(IWorkflowClient inner)
        => new DistributedLockingWorkflowClient(inner, _distributedLocks, _localLocks, _lockTimeout);

    public Task<CanStartWorkflowResult> CanStartWorkflowAsync(string definitionId, StartWorkflowRuntimeParams? options = null)
        => _inner.CanStartWorkflowAsync(definitionId, options);

    public Task<WorkflowExecutionResult> StartWorkflowAsync(string definitionId, StartWorkflowRuntimeParams? options = null)
        => _inner.StartWorkflowAsync(definitionId, options);

    public Task<ICollection<WorkflowExecutionResult>> StartWorkflowsAsync(string activityTypeName, object bookmarkPayload, TriggerWorkflowsOptions? options = null)
        => _inner.StartWorkflowsAsync(activityTypeName, bookmarkPayload, options);

    public Task<WorkflowExecutionResult?> TryStartWorkflowAsync(string definitionId, StartWorkflowRuntimeParams? options = null)
        => _inner.TryStartWorkflowAsync(definitionId, options);

    public Task<WorkflowExecutionResult?> ResumeWorkflowAsync(string workflowInstanceId, ResumeWorkflowRuntimeParams? options = null)
    {
        var ct = options?.CancellationToken ?? CancellationToken.None;
        return WorkflowInstanceLock.RunAsync(
            _distributedLocks, _localLocks, WorkflowInstanceLock.KeyForInstance(workflowInstanceId), _lockTimeout, ct,
            () => _inner.ResumeWorkflowAsync(workflowInstanceId, options));
    }

    public Task<ICollection<WorkflowExecutionResult>> ResumeWorkflowsAsync(string activityTypeName, object bookmarkPayload, TriggerWorkflowsOptions? options = null)
        => _inner.ResumeWorkflowsAsync(activityTypeName, bookmarkPayload, options);

    public Task<TriggerWorkflowsResult> TriggerWorkflowsAsync(string activityTypeName, object bookmarkPayload, TriggerWorkflowsOptions? options = null)
        => _inner.TriggerWorkflowsAsync(activityTypeName, bookmarkPayload, options);

    public Task<WorkflowExecutionResult> ExecuteWorkflowAsync(WorkflowMatch match, ExecuteWorkflowParams? options = null)
        => _inner.ExecuteWorkflowAsync(match, options);

    public Task<CancellationResult> CancelWorkflowAsync(string workflowInstanceId, CancellationToken cancellationToken = default)
        => WorkflowInstanceLock.RunAsync(
            _distributedLocks, _localLocks, WorkflowInstanceLock.KeyForInstance(workflowInstanceId), _lockTimeout, cancellationToken,
            () => _inner.CancelWorkflowAsync(workflowInstanceId, cancellationToken));

    public Task<IEnumerable<WorkflowMatch>> FindWorkflowsAsync(WorkflowsFilter filter, CancellationToken cancellationToken = default)
        => _inner.FindWorkflowsAsync(filter, cancellationToken);

    public Task<WorkflowState?> ExportWorkflowStateAsync(string workflowInstanceId, CancellationToken cancellationToken = default)
        => _inner.ExportWorkflowStateAsync(workflowInstanceId, cancellationToken);

    public Task ImportWorkflowStateAsync(WorkflowState workflowState, CancellationToken cancellationToken = default)
        => WorkflowInstanceLock.RunAsync(
            _distributedLocks, _localLocks, WorkflowInstanceLock.KeyForInstance(workflowState.Id), _lockTimeout, cancellationToken,
            () => _inner.ImportWorkflowStateAsync(workflowState, cancellationToken));

    public Task UpdateBookmarkAsync(StoredBookmark bookmark, CancellationToken cancellationToken = default)
        => _inner.UpdateBookmarkAsync(bookmark, cancellationToken);

    public Task<long> CountRunningWorkflowsAsync(CountRunningWorkflowsRequest request, CancellationToken cancellationToken = default)
        => _inner.CountRunningWorkflowsAsync(request, cancellationToken);
}
#pragma warning restore CS0618

internal sealed class DistributedLockingWorkflowClient : IWorkflowClient
{
    private readonly IWorkflowClient _inner;
    private readonly IDistributedLockProvider? _distributedLocks;
    private readonly BrainCellInstanceLocks? _localLocks;
    private readonly TimeSpan _lockTimeout;

    public DistributedLockingWorkflowClient(
        IWorkflowClient inner,
        IDistributedLockProvider? distributedLocks,
        BrainCellInstanceLocks? localLocks,
        TimeSpan lockTimeout)
    {
        _inner = inner;
        _distributedLocks = distributedLocks;
        _localLocks = localLocks;
        _lockTimeout = lockTimeout;
    }

    public string WorkflowInstanceId => _inner.WorkflowInstanceId;

    public Task<CreateWorkflowInstanceResponse> CreateInstanceAsync(
        CreateWorkflowInstanceRequest request,
        CancellationToken cancellationToken = default)
        => _inner.CreateInstanceAsync(request, cancellationToken);

    public Task<RunWorkflowInstanceResponse> RunInstanceAsync(
        RunWorkflowInstanceRequest request,
        CancellationToken cancellationToken = default)
        => WorkflowInstanceLock.RunAsync(
            _distributedLocks, _localLocks, WorkflowInstanceLock.KeyForInstance(WorkflowInstanceId), _lockTimeout, cancellationToken,
            async () =>
            {
                // When resuming a specific bookmark (e.g. a DelayFor timer firing via
                // ResumeWorkflowTask or a bridge resume), re-verify against the post-lock
                // persisted WorkflowState that the instance is still running and the bookmark
                // still exists. If a competing cell already resolved the wait or finished the
                // instance while we waited for the lock, skip cleanly so we never double-execute
                // or overwrite newer state.
                if (!string.IsNullOrEmpty(request?.BookmarkId))
                {
                    WorkflowState? fresh;
                    try
                    {
                        fresh = await _inner.ExportStateAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        fresh = null;
                    }

                    if (fresh is not null
                        && (fresh.Status == WorkflowStatus.Finished
                            || !fresh.Bookmarks.Any(b => string.Equals(b.Id, request.BookmarkId, StringComparison.Ordinal))))
                    {
                        return new RunWorkflowInstanceResponse
                        {
                            WorkflowInstanceId = WorkflowInstanceId,
                            Status = fresh.Status,
                            SubStatus = fresh.SubStatus,
                            Incidents = fresh.Incidents,
                        };
                    }
                }

                return await _inner.RunInstanceAsync(request!, cancellationToken).ConfigureAwait(false);
            });

    public Task<RunWorkflowInstanceResponse> CreateAndRunInstanceAsync(
        CreateAndRunWorkflowInstanceRequest request,
        CancellationToken cancellationToken = default)
        => WorkflowInstanceLock.RunAsync(
            _distributedLocks, _localLocks, WorkflowInstanceLock.KeyForInstance(WorkflowInstanceId), _lockTimeout, cancellationToken,
            () => _inner.CreateAndRunInstanceAsync(request, cancellationToken));

    public Task CancelAsync(CancellationToken cancellationToken = default)
        => WorkflowInstanceLock.RunAsync(
            _distributedLocks, _localLocks, WorkflowInstanceLock.KeyForInstance(WorkflowInstanceId), _lockTimeout, cancellationToken,
            () => _inner.CancelAsync(cancellationToken));

    public Task<WorkflowState> ExportStateAsync(CancellationToken cancellationToken = default)
        => _inner.ExportStateAsync(cancellationToken);

    public Task<bool> InstanceExistsAsync(CancellationToken cancellationToken = default)
        => _inner.InstanceExistsAsync(cancellationToken);

    public Task ImportStateAsync(WorkflowState workflowState, CancellationToken cancellationToken = default)
        => WorkflowInstanceLock.RunAsync(
            _distributedLocks, _localLocks, WorkflowInstanceLock.KeyForInstance(WorkflowInstanceId), _lockTimeout, cancellationToken,
            () => _inner.ImportStateAsync(workflowState, cancellationToken));
}
