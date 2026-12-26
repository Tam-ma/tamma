using Elsa.Common.DistributedHosting.DistributedLocks;
using Elsa.Scheduling;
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
using Microsoft.Extensions.Logging;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Non-reentrant workflow instance locking helper shared across:
/// <list type="bullet">
///   <item><see cref="DistributedLockingWorkflowRuntime"/> / <see cref="DistributedLockingWorkflowClient"/>
///     (every <see cref="IWorkflowClient"/> execution/resume/cancel, including Elsa's <c>DelayFor</c>
///     timer <c>ResumeWorkflowTask</c>).</item>
///   <item><see cref="ElsaBrainCellBridgeService"/> (load → validate → resume → export, which
///     acquires <c>workflow-instance:{id}</c> once and calls <see cref="DistributedLockingWorkflowRuntime.Inner"/>
///     directly).</item>
/// </list>
///
/// <para>Intentionally stores NO ambient / <c>AsyncLocal</c> held-lock state. Elsa schedules
/// <c>DelayFor</c> timers (<c>System.Timers.Timer</c>) inside a running workflow's execution
/// context; avoiding ambient re-entrancy guarantees timers created under a lock ALWAYS acquire
/// the distributed lock when they fire later. Note: Elsa's built-in <c>WorkflowResumer</c>
/// locks <c>workflow-resumer:{filter}</c> (a distinct key space).</para>
/// </summary>
public static class WorkflowInstanceLock
{
    /// <summary>Matches Elsa's <c>DistributedLockingOptions.LockAcquisitionTimeout</c> default (10 minutes).</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Default reschedule delay when a bookmark/timer resume hits a lock acquisition timeout.</summary>
    public static readonly TimeSpan DefaultTimeoutRescheduleDelay = TimeSpan.FromSeconds(5);

    /// <summary>Canonical per-instance lock name shared by the runtime decorator and the bridge.</summary>
    public static string KeyForInstance(string workflowInstanceId) => $"workflow-instance:{workflowInstanceId}";

    private const string InstanceKeyPrefix = "workflow-instance:";

    internal static bool TryParseInstanceId(string lockKey, out string instanceId)
    {
        if (lockKey.StartsWith(InstanceKeyPrefix, StringComparison.Ordinal) && lockKey.Length > InstanceKeyPrefix.Length)
        {
            instanceId = lockKey[InstanceKeyPrefix.Length..];
            return true;
        }
        instanceId = string.Empty;
        return false;
    }

    public static Task<T> RunAsync<T>(
        IDistributedLockProvider? distributedLocks,
        BrainCellInstanceLocks? localLocks,
        string lockKey,
        TimeSpan timeout,
        CancellationToken ct,
        Func<Task<T>> action,
        IRunClaimFence? claimFence = null,
        bool createClaimIfMissing = false)
        => RunAsync(distributedLocks, localLocks, lockKey, timeout, ct, _ => action(), claimFence, createClaimIfMissing);

    /// <summary>
    /// True when <paramref name="provider"/> provides real locking. Elsa's
    /// <see cref="NoopDistributedSynchronizationProvider"/> hands out handles that lock nothing, so treating
    /// it as present would silently bypass <see cref="BrainCellInstanceLocks"/>.
    /// </summary>
    public static bool IsEffectiveDistributedLock(IDistributedLockProvider? provider)
        => provider is not null and not NoopDistributedSynchronizationProvider;

    public static async Task<T> RunAsync<T>(
        IDistributedLockProvider? distributedLocks,
        BrainCellInstanceLocks? localLocks,
        string lockKey,
        TimeSpan timeout,
        CancellationToken ct,
        Func<CancellationToken, Task<T>> action,
        IRunClaimFence? claimFence = null,
        bool createClaimIfMissing = false)
    {
        IAsyncDisposable? handle = null;
        CancellationToken handleLost = CancellationToken.None;
        if (IsEffectiveDistributedLock(distributedLocks))
        {
            var distHandle = await distributedLocks!.AcquireLockAsync(lockKey, timeout, ct).ConfigureAwait(false);
            handle = distHandle;
            handleLost = distHandle.HandleLostToken;
        }
        else if (localLocks is not null)
        {
            var local = await localLocks.AcquireAsync(lockKey, ct).ConfigureAwait(false);
            handle = new SyncToAsyncDisposable(local);
        }

        CancellationTokenSource? linked = null;
        IDisposable? claimScope = null;
        string? claimedInstanceId = null;
        long claimedGeneration = 0;
        try
        {
            var effectiveCt = ct;
            if (handleLost.CanBeCanceled)
            {
                linked = CancellationTokenSource.CreateLinkedTokenSource(ct, handleLost);
                effectiveCt = linked.Token;
            }

            if (claimFence is not null && TryParseInstanceId(lockKey, out var instanceId))
            {
                claimedInstanceId = instanceId;
                var acquisition = await claimFence.AcquireAsync(instanceId, createClaimIfMissing, effectiveCt)
                    .ConfigureAwait(false);
                if (acquisition is not null)
                {
                    claimedGeneration = acquisition.Generation;
                    claimScope = WorkflowRunClaimContext.Push(new RunClaimLease(
                        instanceId,
                        acquisition.Generation,
                        handleLost,
                        claimFence,
                        acquisition.PreviousClaimedBookmarkId,
                        acquisition.PreviousClaimedInputJson));
                }
            }

            return await action(effectiveCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (handleLost.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // Only translate cancellation caused by the distributed lock handle being lost into
            // RunClaimLostException; genuine caller/request cancellation propagates untouched.
            throw new RunClaimLostException(claimedInstanceId ?? lockKey, claimedGeneration);
        }
        finally
        {
            claimScope?.Dispose();
            linked?.Dispose();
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
        Func<Task> action,
        IRunClaimFence? claimFence = null,
        bool createClaimIfMissing = false)
        => RunAsync(distributedLocks, localLocks, lockKey, timeout, ct, async _ =>
        {
            await action().ConfigureAwait(false);
            return true;
        }, claimFence, createClaimIfMissing);

    public static Task RunAsync(
        IDistributedLockProvider? distributedLocks,
        BrainCellInstanceLocks? localLocks,
        string lockKey,
        TimeSpan timeout,
        CancellationToken ct,
        Func<CancellationToken, Task> action,
        IRunClaimFence? claimFence = null,
        bool createClaimIfMissing = false)
        => RunAsync(distributedLocks, localLocks, lockKey, timeout, ct, async lockCt =>
        {
            await action(lockCt).ConfigureAwait(false);
            return true;
        }, claimFence, createClaimIfMissing);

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
/// pool Postgres database. If a bookmark/timer resume hits a lock acquisition timeout (for example
/// while waiting behind a long-running SaaS workflow or a saturated lock pool), it reschedules the
/// bookmark via <see cref="IWorkflowScheduler"/> rather than dropping the timer until restart.</para>
/// </summary>
#pragma warning disable CS0618 // Forwarding obsolete IWorkflowRuntime members to inner runtime
public sealed class DistributedLockingWorkflowRuntime : IWorkflowRuntime
{
    private readonly IWorkflowRuntime _inner;
    private readonly IDistributedLockProvider? _distributedLocks;
    private readonly BrainCellInstanceLocks? _localLocks;
    private readonly TimeSpan _lockTimeout;
    private readonly IWorkflowScheduler? _workflowScheduler;
    private readonly TimeSpan _timeoutRescheduleDelay;
    private readonly ILogger<DistributedLockingWorkflowRuntime>? _logger;
    private readonly IRunClaimFence? _claimFence;
    private readonly IWorkflowStartLedger? _startLedger;

    public DistributedLockingWorkflowRuntime(
        IWorkflowRuntime inner,
        IDistributedLockProvider? distributedLocks,
        BrainCellInstanceLocks? localLocks = null,
        TimeSpan? lockTimeout = null,
        IWorkflowScheduler? workflowScheduler = null,
        TimeSpan? timeoutRescheduleDelay = null,
        ILogger<DistributedLockingWorkflowRuntime>? logger = null,
        IRunClaimFence? claimFence = null,
        IWorkflowStartLedger? startLedger = null)
    {
        _inner = inner;
        _distributedLocks = distributedLocks;
        _localLocks = localLocks;
        _lockTimeout = lockTimeout is { } t && t > TimeSpan.Zero ? t : WorkflowInstanceLock.DefaultTimeout;
        _workflowScheduler = workflowScheduler;
        _timeoutRescheduleDelay = timeoutRescheduleDelay is { } d && d > TimeSpan.Zero
            ? d
            : WorkflowInstanceLock.DefaultTimeoutRescheduleDelay;
        _logger = logger;
        _claimFence = claimFence;
        _startLedger = startLedger;
    }

    /// <summary>
    /// The underlying undecorated <see cref="IWorkflowRuntime"/>. Callers that already hold
    /// <see cref="WorkflowInstanceLock.KeyForInstance"/> (specifically <see cref="ElsaBrainCellBridgeService"/>)
    /// execute against <see cref="Inner"/> so no ambient re-entrancy state is ever needed.
    /// </summary>
    public IWorkflowRuntime Inner => _inner;

    /// <summary>Lock providers this decorator uses; exposed so callers unwrapping <see cref="Inner"/> acquire the exact same lock.</summary>
    internal IDistributedLockProvider? DistributedLocks => _distributedLocks;
    internal BrainCellInstanceLocks? LocalLocks => _localLocks;

    /// <summary>Configured lock acquisition timeout applied to every decorated runtime call.</summary>
    public TimeSpan LockTimeout => _lockTimeout;

    public async ValueTask<IWorkflowClient> CreateClientAsync(CancellationToken cancellationToken = default)
        => Wrap(await _inner.CreateClientAsync(cancellationToken).ConfigureAwait(false));

    public async ValueTask<IWorkflowClient> CreateClientAsync(string? workflowInstanceId, CancellationToken cancellationToken = default)
        => Wrap(await _inner.CreateClientAsync(workflowInstanceId, cancellationToken).ConfigureAwait(false));

    private IWorkflowClient Wrap(IWorkflowClient inner)
        => new DistributedLockingWorkflowClient(
            inner, _distributedLocks, _localLocks, _lockTimeout,
            _workflowScheduler, _timeoutRescheduleDelay, _logger, _claimFence, _startLedger);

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
            () => _inner.ResumeWorkflowAsync(workflowInstanceId, options), _claimFence);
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
            lockCt => _inner.CancelWorkflowAsync(workflowInstanceId, lockCt), _claimFence);

    public Task<IEnumerable<WorkflowMatch>> FindWorkflowsAsync(WorkflowsFilter filter, CancellationToken cancellationToken = default)
        => _inner.FindWorkflowsAsync(filter, cancellationToken);

    public Task<WorkflowState?> ExportWorkflowStateAsync(string workflowInstanceId, CancellationToken cancellationToken = default)
        => _inner.ExportWorkflowStateAsync(workflowInstanceId, cancellationToken);

    public Task ImportWorkflowStateAsync(WorkflowState workflowState, CancellationToken cancellationToken = default)
        => WorkflowInstanceLock.RunAsync(
            _distributedLocks, _localLocks, WorkflowInstanceLock.KeyForInstance(workflowState.Id), _lockTimeout, cancellationToken,
            lockCt => _inner.ImportWorkflowStateAsync(workflowState, lockCt), _claimFence);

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
    private readonly IWorkflowScheduler? _workflowScheduler;
    private readonly TimeSpan _timeoutRescheduleDelay;
    private readonly ILogger? _logger;
    private readonly IRunClaimFence? _claimFence;
    private readonly IWorkflowStartLedger? _startLedger;

    public DistributedLockingWorkflowClient(
        IWorkflowClient inner,
        IDistributedLockProvider? distributedLocks,
        BrainCellInstanceLocks? localLocks,
        TimeSpan lockTimeout,
        IWorkflowScheduler? workflowScheduler = null,
        TimeSpan? timeoutRescheduleDelay = null,
        ILogger? logger = null,
        IRunClaimFence? claimFence = null,
        IWorkflowStartLedger? startLedger = null)
    {
        _inner = inner;
        _distributedLocks = distributedLocks;
        _localLocks = localLocks;
        _lockTimeout = lockTimeout;
        _workflowScheduler = workflowScheduler;
        _timeoutRescheduleDelay = timeoutRescheduleDelay ?? WorkflowInstanceLock.DefaultTimeoutRescheduleDelay;
        _logger = logger;
        _claimFence = claimFence;
        _startLedger = startLedger;
    }

    public string WorkflowInstanceId => _inner.WorkflowInstanceId;

    public Task<CreateWorkflowInstanceResponse> CreateInstanceAsync(
        CreateWorkflowInstanceRequest request,
        CancellationToken cancellationToken = default)
        => _inner.CreateInstanceAsync(request, cancellationToken);

    public async Task<RunWorkflowInstanceResponse> RunInstanceAsync(
        RunWorkflowInstanceRequest request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await WorkflowInstanceLock.RunAsync(
                _distributedLocks, _localLocks, WorkflowInstanceLock.KeyForInstance(WorkflowInstanceId), _lockTimeout, cancellationToken,
                async lockCt =>
                {
                    // When resuming a specific bookmark (e.g. a DelayFor timer firing via
                    // ResumeWorkflowTask), re-verify against the post-lock persisted WorkflowState
                    // that the instance is still running and the bookmark still exists. If a
                    // competing cell already resolved the wait or finished the instance while we
                    // waited for the lock, skip cleanly so we never double-execute or overwrite
                    // newer state.
                    if (!string.IsNullOrEmpty(request?.BookmarkId))
                    {
                        // Let ExportStateAsync exceptions propagate so SingleFireScheduler retries
                        // ResumeWorkflowTask instead of skipping StoredClaimFinisher and expiring a
                        // wait that already has a stored approval.
                        // Elsa answers null when it could not read the saved state: that is a failure too.
                        var fresh = await _inner.ExportStateAsync(lockCt).ConfigureAwait(false)
                            ?? throw new InvalidOperationException("The saved workflow state could not be read; the resume must be tried again.");
                        (fresh, _) = await StoredClaimFinisher.FinishIfPendingAsync(_inner, fresh, bookmarks: null, lockCt)
                            .ConfigureAwait(false);

                        if (fresh.Status == WorkflowStatus.Finished
                            || !fresh.Bookmarks.Any(b => string.Equals(b.Id, request.BookmarkId, StringComparison.Ordinal)))
                        {
                            if (fresh.Status == WorkflowStatus.Finished && ElsaBrainCellBridgeService.IsBrainCellRoot(fresh))
                                await ElsaBrainCellBridgeService.TryAdoptOrMarkEndedBestEffortAsync(
                                    _startLedger, fresh, _logger, lockCt).ConfigureAwait(false);
                            return new RunWorkflowInstanceResponse
                            {
                                WorkflowInstanceId = WorkflowInstanceId,
                                Status = fresh.Status,
                                SubStatus = fresh.SubStatus,
                                Incidents = fresh.Incidents,
                            };
                        }
                    }
                    else if (request?.ActivityHandle is null
                             && string.IsNullOrEmpty(request?.TriggerActivityId)
                             && (request?.Input is null || request.Input.Count == 0))
                    {
                        // Guard untargeted interrupted-workflow restarts: do not disturb an already
                        // suspended/finished run, a deleted run, or an incomplete brain-cell start
                        // (which lacks transient start inputs and is finished by the next StartAsync).
                        WorkflowState? fresh;
                        try
                        {
                            fresh = await _inner.ExportStateAsync(lockCt).ConfigureAwait(false);
                        }
                        catch (Elsa.Workflows.Runtime.Exceptions.WorkflowInstanceNotFoundException)
                        {
                            return new RunWorkflowInstanceResponse
                            {
                                WorkflowInstanceId = WorkflowInstanceId,
                                Status = WorkflowStatus.Finished,
                                SubStatus = WorkflowSubStatus.Cancelled,
                            };
                        }

                        if (fresh is null
                            || fresh.Status == WorkflowStatus.Finished
                            || fresh.SubStatus == WorkflowSubStatus.Suspended
                            || (ElsaBrainCellBridgeService.IsHalfMade(fresh)
                                && ElsaBrainCellBridgeService.PropString(fresh, ElsaBrainCellBridgeService.PropRunId) is not null))
                        {
                            if (fresh is { Status: WorkflowStatus.Finished } && ElsaBrainCellBridgeService.IsBrainCellRoot(fresh))
                                await ElsaBrainCellBridgeService.TryAdoptOrMarkEndedBestEffortAsync(
                                    _startLedger, fresh, _logger, lockCt).ConfigureAwait(false);
                            return new RunWorkflowInstanceResponse
                            {
                                WorkflowInstanceId = WorkflowInstanceId,
                                Status = fresh?.Status ?? WorkflowStatus.Finished,
                                SubStatus = fresh?.SubStatus ?? WorkflowSubStatus.Cancelled,
                                Incidents = fresh?.Incidents ?? [],
                            };
                        }
                    }

                    var response = await _inner.RunInstanceAsync(request!, lockCt).ConfigureAwait(false);
                    if (response.Status == WorkflowStatus.Finished && _startLedger is not null)
                    {
                        try
                        {
                            var done = await _inner.ExportStateAsync(lockCt).ConfigureAwait(false);
                            if (done is not null && ElsaBrainCellBridgeService.IsBrainCellRoot(done))
                                await ElsaBrainCellBridgeService.TryAdoptOrMarkEndedBestEffortAsync(
                                    _startLedger, done, _logger, lockCt).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            _logger?.LogWarning("Brain cell start ledger could not inspect finished instance {InstanceId} ({Error})",
                                WorkflowInstanceId, ex.GetType().Name);
                        }
                    }
                    return response;
                }, _claimFence).ConfigureAwait(false);
        }
        catch (TimeoutException ex) when (!string.IsNullOrEmpty(request?.BookmarkId) && _workflowScheduler is not null)
        {
            // Rather than losing a scheduled timer until the next host restart when lock
            // acquisition times out (e.g. behind a long-running workflow or saturated lock pool),
            // reschedule the bookmark resume shortly into the future.
            var retryAt = DateTimeOffset.UtcNow + _timeoutRescheduleDelay;
            var taskName = $"tamma-lock-retry:{WorkflowInstanceId}:{request.BookmarkId}";
            _logger?.LogWarning(
                ex,
                "Timed out acquiring lock for workflow {WorkflowInstanceId} bookmark {BookmarkId} after {Timeout}; rescheduling resume for {RetryAt}",
                WorkflowInstanceId, request.BookmarkId, _lockTimeout, retryAt);

            await _workflowScheduler.ScheduleAtAsync(
                taskName,
                new ScheduleExistingWorkflowInstanceRequest
                {
                    WorkflowInstanceId = WorkflowInstanceId,
                    BookmarkId = request.BookmarkId,
                    ActivityHandle = request.ActivityHandle,
                    Input = request.Input,
                    Properties = request.Properties,
                },
                retryAt,
                CancellationToken.None).ConfigureAwait(false);

            return new RunWorkflowInstanceResponse
            {
                WorkflowInstanceId = WorkflowInstanceId,
                Status = WorkflowStatus.Running,
                SubStatus = WorkflowSubStatus.Suspended,
            };
        }
    }

    public Task<RunWorkflowInstanceResponse> CreateAndRunInstanceAsync(
        CreateAndRunWorkflowInstanceRequest request,
        CancellationToken cancellationToken = default)
        => WorkflowInstanceLock.RunAsync(
            _distributedLocks, _localLocks, WorkflowInstanceLock.KeyForInstance(WorkflowInstanceId), _lockTimeout, cancellationToken,
            lockCt => _inner.CreateAndRunInstanceAsync(request, lockCt), _claimFence, createClaimIfMissing: true);

    public Task CancelAsync(CancellationToken cancellationToken = default)
        => WorkflowInstanceLock.RunAsync(
            _distributedLocks, _localLocks, WorkflowInstanceLock.KeyForInstance(WorkflowInstanceId), _lockTimeout, cancellationToken,
            lockCt => _inner.CancelAsync(lockCt), _claimFence);

    public Task<WorkflowState> ExportStateAsync(CancellationToken cancellationToken = default)
        => _inner.ExportStateAsync(cancellationToken);

    public Task<bool> InstanceExistsAsync(CancellationToken cancellationToken = default)
        => _inner.InstanceExistsAsync(cancellationToken);

    public Task ImportStateAsync(WorkflowState workflowState, CancellationToken cancellationToken = default)
        => WorkflowInstanceLock.RunAsync(
            _distributedLocks, _localLocks, WorkflowInstanceLock.KeyForInstance(WorkflowInstanceId), _lockTimeout, cancellationToken,
            lockCt => _inner.ImportStateAsync(workflowState, lockCt), _claimFence);
}
