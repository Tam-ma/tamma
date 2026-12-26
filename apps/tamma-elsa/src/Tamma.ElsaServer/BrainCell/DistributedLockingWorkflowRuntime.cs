using Elsa.Common.DistributedHosting.DistributedLocks;
using Elsa.Scheduling;
using Elsa.Workflows;
using Elsa.Workflows.Helpers;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Exceptions;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;
using Tamma.ElsaServer.Endpoints;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>Reason a Brain run was not executed by <see cref="WorkflowInstanceLock.EnterRunAsync{T}"/>.</summary>
public enum BrainRunDeferKind
{
    /// <summary>This cell has not completed startup seeding or flow-store activation yet.</summary>
    NotReady,
    /// <summary>Run belongs to another pool, requires a newer engine, or cannot be read by this cell.</summary>
    Ineligible,
    /// <summary>Run has a pending receipt or bookmark that cannot be settled/resumed yet.</summary>
    Deferred,
}

/// <summary>
/// Thrown when acquiring a workflow instance's advisory or local lock times out because another
/// holder owns it, distinguishing a busy lock from a storage or database read/write timeout.
/// </summary>
public sealed class WorkflowInstanceLockBusyException(string lockKey, TimeSpan timeout, Exception? innerException = null)
    : Exception($"Timed out waiting for lock '{lockKey}' after {timeout.TotalSeconds:0.#}s.", innerException)
{
    public string LockKey { get; } = lockKey;
    public TimeSpan Timeout { get; } = timeout;
}

/// <summary>
/// Distinguishes "not executed" (cell not ready, run ineligible, or pending receipt deferred) from
/// "already done" so callers, schedulers, sweeps, and the bookmark queue handle each outcome safely.
/// </summary>
public sealed class BrainRunDeferredException(string instanceId, BrainRunDeferKind kind, TimeSpan? retryAfter = null)
    : Exception($"Brain run '{instanceId}' was not executed ({kind}).")
{
    public string InstanceId { get; } = instanceId;
    public BrainRunDeferKind Kind { get; } = kind;
    /// <summary>Optional explicit wait before retrying (e.g. when a Brain delay is checked against the database clock and is still in the future).</summary>
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>
/// Context handed to callers inside <see cref="WorkflowInstanceLock.EnterRunAsync{T}"/> after the
/// instance lock, eligibility checks, durable claim, and stored-receipt settlement have all succeeded.
/// </summary>
internal sealed record LockedBrainRun(
    IWorkflowClient Client,
    WorkflowState? State,
    StoredReceiptStatus ReceiptStatus,
    SettledStoredReceipt? SettledReceipt,
    CancellationToken LockToken);

/// <summary>
/// Non-reentrant workflow instance locking and single-entry run access shared across every path
/// that touches a run: HTTP endpoints (<c>next-step</c>, <c>respond</c>, <c>continue</c>, start
/// replay, <c>cancel</c>), expiry (root and children), retention, timers, sweeps, and Elsa's older
/// <c>ResumeWorkflowAsync</c> / <c>ExecuteWorkflowAsync</c>.
///
/// <para>Intentionally stores NO ambient / <c>AsyncLocal</c> held-lock state so timers created under
/// a lock always acquire the distributed lock when they fire later.</para>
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

    public static bool IsEffectiveDistributedLock(IDistributedLockProvider? provider)
        => provider is not null and not NoopDistributedSynchronizationProvider;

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

    public static Task<T> RunAsync<T>(
        IDistributedLockProvider? distributedLocks,
        BrainCellInstanceLocks? localLocks,
        string lockKey,
        TimeSpan timeout,
        CancellationToken ct,
        Func<CancellationToken, Task<T>> action,
        IRunClaimFence? claimFence = null,
        bool createClaimIfMissing = false)
        => RunIfEligibleAsync(
            distributedLocks, localLocks, lockKey, timeout, ct,
            preCheckBeforeClaim: null,
            action, claimFence, createClaimIfMissing);

    /// <summary>
    /// Acquires the advisory/local lock first, runs <paramref name="preCheckBeforeClaim"/> BEFORE
    /// touching <paramref name="claimFence"/> so refused calls change nothing (no generation bump
    /// and no timestamp update), and only then acquires the durable claim and runs <paramref name="action"/>.
    /// </summary>
    public static async Task<T> RunIfEligibleAsync<T>(
        IDistributedLockProvider? distributedLocks,
        BrainCellInstanceLocks? localLocks,
        string lockKey,
        TimeSpan timeout,
        CancellationToken ct,
        Func<CancellationToken, Task<(bool Eligible, T SkipResult)>>? preCheckBeforeClaim,
        Func<CancellationToken, Task<T>> action,
        IRunClaimFence? claimFence = null,
        bool createClaimIfMissing = false,
        TimeSpan? claimTimeout = null)
    {
        IAsyncDisposable? handle = null;
        CancellationToken handleLost = CancellationToken.None;
        if (IsEffectiveDistributedLock(distributedLocks))
        {
            try
            {
                var distHandle = await distributedLocks!.AcquireLockAsync(lockKey, timeout, ct).ConfigureAwait(false);
                handle = distHandle;
                handleLost = distHandle.HandleLostToken;
            }
            catch (TimeoutException ex)
            {
                throw new WorkflowInstanceLockBusyException(lockKey, timeout, ex);
            }
        }
        else if (localLocks is not null)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (timeout != Timeout.InfiniteTimeSpan)
                timeoutCts.CancelAfter(timeout);
            try
            {
                var local = await localLocks.AcquireAsync(lockKey, timeoutCts.Token).ConfigureAwait(false);
                handle = new SyncToAsyncDisposable(local);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new WorkflowInstanceLockBusyException(lockKey, timeout, ex);
            }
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

            if (preCheckBeforeClaim is not null)
            {
                var (eligible, skipResult) = await preCheckBeforeClaim(effectiveCt).ConfigureAwait(false);
                if (!eligible)
                    return skipResult;
            }

            if (claimFence is not null && TryParseInstanceId(lockKey, out var instanceId))
            {
                claimedInstanceId = instanceId;
                var effectiveClaimTimeout = claimTimeout is { } ctVal && ctVal > TimeSpan.Zero
                    ? ctVal
                    : TimeSpan.FromSeconds(BrainCellOptions.DefaultClaimOperationTimeoutSeconds);
                RunClaimAcquisition? acquisition;
                using (var claimTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(effectiveCt))
                {
                    claimTimeoutCts.CancelAfter(effectiveClaimTimeout);
                    try
                    {
                        acquisition = await claimFence.AcquireAsync(instanceId, createClaimIfMissing, claimTimeoutCts.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!effectiveCt.IsCancellationRequested)
                    {
                        throw new TimeoutException(
                            $"Timed out acquiring durable claim for '{instanceId}' after {effectiveClaimTimeout.TotalSeconds:0.#}s.");
                    }
                }
                if (acquisition is not null)
                {
                    claimedGeneration = acquisition.Generation;
                    claimScope = WorkflowRunClaimContext.Push(new RunClaimLease(
                        instanceId,
                        acquisition.Generation,
                        handleLost,
                        claimFence,
                        acquisition.PreviousClaimedBookmarkId,
                        acquisition.PreviousClaimedInputJson,
                        acquisition.DatabaseUtcNow));
                }
            }

            return await action(effectiveCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (handleLost.IsCancellationRequested && !ct.IsCancellationRequested)
        {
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

    /// <summary>
    /// Single entry point for locking a run, checking eligibility BEFORE touching its claim
    /// (order: owner, engine version, readable, ready -> claim), and settling any pending receipt
    /// before invoking <paramref name="action"/>.
    ///
    /// <para>When settling returns <see cref="StoredReceiptStatus.Deferred"/>, <paramref name="action"/>
    /// is never called: either <paramref name="onDeferred"/> handles it (e.g. HTTP 503) or
    /// <see cref="BrainRunDeferredException"/> is thrown.</para>
    /// </summary>
    internal static Task<T> EnterRunAsync<T>(
        IDistributedLockProvider? distributedLocks,
        BrainCellInstanceLocks? localLocks,
        IWorkflowRuntime innerRuntime,
        string instanceId,
        TimeSpan timeout,
        CancellationToken ct,
        Func<LockedBrainRun, Task<T>> action,
        IRunClaimFence? claimFence = null,
        IBookmarkStore? bookmarks = null,
        BrainCellOptions? brainCellOptions = null,
        WorkflowSeedReadiness? readiness = null,
        BrainFlowStoreState? flowState = null,
        bool checkReadiness = true,
        bool allowUnreadable = false,
        bool pruneOrphans = true,
        Func<WorkflowState?, CancellationToken, Task<(bool Continue, T Result)>>? preCheckBeforeClaim = null,
        Func<WorkflowState, string, CancellationToken, Task>? beforeSettleStoredReceipt = null,
        Func<WorkflowState, CancellationToken, Task<bool>>? cancelRequestedCheck = null,
        Func<BrainRunDeferKind, T>? onRefused = null,
        TimeSpan? claimTimeout = null,
        IWorkflowInstanceStore? instances = null,
        bool settlePendingReceipts = true)
    {
        var effectiveClaimTimeout = claimTimeout
            ?? brainCellOptions?.ClaimOperationTimeout
            ?? TimeSpan.FromSeconds(BrainCellOptions.DefaultClaimOperationTimeoutSeconds);
        return RunIfEligibleAsync<T>(
            distributedLocks,
            localLocks,
            KeyForInstance(instanceId),
            timeout,
            ct,
            preCheckBeforeClaim: async lockCt =>
            {
                WorkflowState? preState = null;
                var needPreState = preCheckBeforeClaim is not null || brainCellOptions is { Enabled: true };
                if (needPreState)
                {
                    var preClient = await innerRuntime.CreateClientAsync(instanceId, lockCt).ConfigureAwait(false);
                    preState = await SafeExportStateAsync(preClient, lockCt).ConfigureAwait(false);
                }

                if (preCheckBeforeClaim is not null)
                {
                    var (cont, skipResult) = await preCheckBeforeClaim(preState, lockCt).ConfigureAwait(false);
                    if (!cont)
                        return (false, skipResult);
                }

                if (preState is not null
                    && DistributedLockingWorkflowRuntime.CheckBrainRunEligibility(
                        preState, brainCellOptions, readiness, checkReadiness, allowUnreadable) is { } deferKind)
                {
                    if (onRefused is not null)
                        return (false, onRefused(deferKind));
                    throw new BrainRunDeferredException(instanceId, deferKind);
                }

                // An unreadable run with a pending receipt must be refused BEFORE taking a claim
                // so neither claim generation nor updated_at changes on refusal.
                if (preState is not null
                    && allowUnreadable
                    && claimFence is not null
                    && ElsaBrainCellBridgeService.CheckUnreadablePending(preState) is not null
                    && await claimFence.HasStoredInputAsync(instanceId, lockCt).ConfigureAwait(false))
                {
                    if (onRefused is not null)
                        return (false, onRefused(BrainRunDeferKind.Deferred));
                    throw new BrainRunDeferredException(instanceId, BrainRunDeferKind.Deferred);
                }

                return (true, default!);
            },
            action: async lockCt =>
            {
                var client = await innerRuntime.CreateClientAsync(instanceId, lockCt).ConfigureAwait(false);
                var fresh = await SafeExportStateAsync(client, lockCt).ConfigureAwait(false);

                if (fresh is not null
                    && DistributedLockingWorkflowRuntime.CheckBrainRunEligibility(
                        fresh, brainCellOptions, readiness, checkReadiness, allowUnreadable) is { } deferKind)
                {
                    if (onRefused is not null)
                        return onRefused(deferKind);
                    throw new BrainRunDeferredException(instanceId, deferKind);
                }

                // Keep cancellation checks ahead of settlement so cancel-requested runs are never
                // advanced before cancellation finishes.
                var skipSettleForCancel = false;
                if (fresh is not null && cancelRequestedCheck is not null)
                    skipSettleForCancel = await cancelRequestedCheck(fresh, lockCt).ConfigureAwait(false);

                var status = StoredReceiptStatus.None;
                SettledStoredReceipt? settled = null;

                if (settlePendingReceipts && !skipSettleForCancel && fresh is not null && StoredReceiptSettler.HasPending(fresh.Id))
                {
                    // Never settle a pending receipt on an unreadable run (even on cancel/retention).
                    if (allowUnreadable && ElsaBrainCellBridgeService.CheckUnreadablePending(fresh) is not null)
                    {
                        if (onRefused is not null)
                            return onRefused(BrainRunDeferKind.Deferred);
                        throw new BrainRunDeferredException(instanceId, BrainRunDeferKind.Deferred);
                    }

                    if (beforeSettleStoredReceipt is not null
                        && WorkflowRunClaimContext.CurrentLeaseFor(fresh.Id)?.PreviousClaimedBookmarkId is { Length: > 0 } claimedBm)
                    {
                        await beforeSettleStoredReceipt(fresh, claimedBm, lockCt).ConfigureAwait(false);
                    }

                    var result = await StoredReceiptSettler.SettleIfPendingAsync(
                        client, fresh, bookmarks, lockCt, pruneOrphans: pruneOrphans, instances: instances).ConfigureAwait(false);
                    fresh = result.State;
                    status = result.Status;
                    settled = result.Settled;

                    if (status == StoredReceiptStatus.Deferred)
                    {
                        if (onRefused is not null)
                            return onRefused(BrainRunDeferKind.Deferred);
                        throw new BrainRunDeferredException(instanceId, BrainRunDeferKind.Deferred);
                    }

                    if (DistributedLockingWorkflowRuntime.CheckBrainRunEligibility(
                            fresh, brainCellOptions, readiness, checkReadiness, allowUnreadable) is { } postDeferKind)
                    {
                        if (onRefused is not null)
                            return onRefused(postDeferKind);
                        throw new BrainRunDeferredException(instanceId, postDeferKind);
                    }
                }

                return await action(new LockedBrainRun(client, fresh, status, settled, lockCt)).ConfigureAwait(false);
            },
            claimFence,
            createClaimIfMissing: false,
            claimTimeout: effectiveClaimTimeout);
    }

    private static async Task<WorkflowState?> SafeExportStateAsync(IWorkflowClient client, CancellationToken ct)
    {
        try
        {
            return await client.ExportStateAsync(ct).ConfigureAwait(false);
        }
        catch (WorkflowInstanceNotFoundException)
        {
            return null;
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
/// execution/resume/cancel — including <c>DelayFor</c> timers and Elsa's older
/// <c>ResumeWorkflowAsync</c> / <c>ExecuteWorkflowAsync</c> — goes through
/// <see cref="WorkflowInstanceLock.EnterRunAsync{T}"/> without double-locking.
/// </summary>
#pragma warning disable CS0618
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
    private readonly BrainCellOptions? _brainCellOptions;
    private readonly WorkflowSeedReadiness? _readiness;
    private readonly BrainFlowStoreState? _flowState;
    private readonly IWorkflowInstanceStore? _instances;

    public DistributedLockingWorkflowRuntime(
        IWorkflowRuntime inner,
        IDistributedLockProvider? distributedLocks,
        BrainCellInstanceLocks? localLocks = null,
        TimeSpan? lockTimeout = null,
        IWorkflowScheduler? workflowScheduler = null,
        TimeSpan? timeoutRescheduleDelay = null,
        ILogger<DistributedLockingWorkflowRuntime>? logger = null,
        IRunClaimFence? claimFence = null,
        BrainCellOptions? brainCellOptions = null,
        WorkflowSeedReadiness? readiness = null,
        BrainFlowStoreState? flowState = null,
        IWorkflowInstanceStore? instances = null)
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
        _brainCellOptions = brainCellOptions;
        _readiness = readiness;
        _flowState = flowState;
        _instances = instances;
    }

    /// <summary>
    /// Single readiness rule shared by bridge, runtime, scheduler, and sweep: an open run uses its
    /// pinned workflow definition and only requires startup seeding readiness.
    /// </summary>
    internal static bool IsCellReady(
        BrainCellOptions? options,
        WorkflowSeedReadiness? seedReadiness)
        => options is not { Enabled: true }
           || seedReadiness is null
           || seedReadiness.IsReady;

    /// <summary>
    /// Eligibility order: owner (pool) -> engine version -> readable -> ready.
    /// Non-Brain runs always return <c>null</c> (eligible).
    /// </summary>
    internal static BrainRunDeferKind? CheckBrainRunEligibility(
        WorkflowState state,
        BrainCellOptions? options,
        WorkflowSeedReadiness? readiness,
        bool checkReadiness = true,
        bool allowUnreadable = false)
    {
        if (options is not { Enabled: true })
            return null;
        if (!ElsaBrainCellBridgeService.IsBrainCellRun(state))
            return null;
        if (!ElsaBrainCellBridgeService.IsRunOf(state, options.Pool))
            return BrainRunDeferKind.Ineligible;
        if (ElsaBrainCellBridgeService.RequiresEngineOf(state) > BrainEngine.ApiVersion)
            return BrainRunDeferKind.Ineligible;
        if (!allowUnreadable && ElsaBrainCellBridgeService.CheckUnreadablePending(state) is not null)
            return BrainRunDeferKind.Ineligible;
        if (checkReadiness && !IsCellReady(options, readiness))
            return BrainRunDeferKind.NotReady;
        return null;
    }

    /// <summary>
    /// Checks an <c>Elsa.Delay</c> bookmark on a Brain run against the claim store's authoritative
    /// database clock inside the locked entry so a cell with a fast local clock never fires early.
    /// </summary>
    internal static async Task EnsureBrainDelayDueAsync(
        WorkflowState state, string bookmarkId, IRunClaimFence? claimFence, CancellationToken ct)
    {
        if (claimFence is null || !ElsaBrainCellBridgeService.IsBrainCellRun(state))
            return;
        var bm = state.Bookmarks.FirstOrDefault(b => string.Equals(b.Id, bookmarkId, StringComparison.Ordinal));
        if (bm is null || !string.Equals(bm.Name, WorkflowDelayDeadline.DelayBookmarkName, StringComparison.Ordinal))
            return;
        if (WorkflowDelayDeadline.ExtractDelayResumeAt(state, bm) is not { } resumeAt)
            return;
        var dbNow = Tamma.Activities.BrainCell.BrainCellRunClock.CurrentUtcNow
            ?? await claimFence.GetCurrentTimeAsync(ct).ConfigureAwait(false);
        if (dbNow < resumeAt)
            throw new BrainRunDeferredException(state.Id, BrainRunDeferKind.Deferred, resumeAt - dbNow);
    }

    public IWorkflowRuntime Inner => _inner;
    internal IDistributedLockProvider? DistributedLocks => _distributedLocks;
    internal BrainCellInstanceLocks? LocalLocks => _localLocks;
    internal BrainCellOptions? BrainCellOptions => _brainCellOptions;
    internal WorkflowSeedReadiness? Readiness => _readiness;
    internal BrainFlowStoreState? FlowState => _flowState;
    public TimeSpan LockTimeout => _lockTimeout;

    public async ValueTask<IWorkflowClient> CreateClientAsync(CancellationToken cancellationToken = default)
        => Wrap(await _inner.CreateClientAsync(cancellationToken).ConfigureAwait(false));

    public async ValueTask<IWorkflowClient> CreateClientAsync(string? workflowInstanceId, CancellationToken cancellationToken = default)
        => Wrap(await _inner.CreateClientAsync(workflowInstanceId, cancellationToken).ConfigureAwait(false));

    private IWorkflowClient Wrap(IWorkflowClient inner)
        => new DistributedLockingWorkflowClient(
            inner, _inner, _distributedLocks, _localLocks, _lockTimeout,
            _workflowScheduler, _timeoutRescheduleDelay, _logger, _claimFence,
            _brainCellOptions, _readiness, _flowState, _instances);

    public Task<CanStartWorkflowResult> CanStartWorkflowAsync(string definitionId, StartWorkflowRuntimeParams? options = null)
        => _inner.CanStartWorkflowAsync(definitionId, options);

    public Task<WorkflowExecutionResult> StartWorkflowAsync(string definitionId, StartWorkflowRuntimeParams? options = null)
        => _inner.StartWorkflowAsync(definitionId, options);

    public Task<ICollection<WorkflowExecutionResult>> StartWorkflowsAsync(string activityTypeName, object bookmarkPayload, TriggerWorkflowsOptions? options = null)
        => _inner.StartWorkflowsAsync(activityTypeName, bookmarkPayload, options);

    public Task<WorkflowExecutionResult?> TryStartWorkflowAsync(string definitionId, StartWorkflowRuntimeParams? options = null)
        => _inner.TryStartWorkflowAsync(definitionId, options);

    public async Task<WorkflowExecutionResult?> ResumeWorkflowAsync(string workflowInstanceId, ResumeWorkflowRuntimeParams? options = null)
    {
        var ct = options?.CancellationToken ?? CancellationToken.None;
        var bookmarkId = options?.BookmarkId;
        var hasBookmark = !string.IsNullOrEmpty(bookmarkId);
        try
        {
            return await WorkflowInstanceLock.EnterRunAsync<WorkflowExecutionResult?>(
                _distributedLocks, _localLocks, _inner, workflowInstanceId, _lockTimeout, ct,
                async run =>
                {
                    if (run.State is null)
                    {
                        if (hasBookmark)
                            throw new InvalidOperationException("The saved workflow state could not be read; the resume must be tried again.");
                        return await _inner.ResumeWorkflowAsync(workflowInstanceId, options).ConfigureAwait(false);
                    }

                    if (hasBookmark)
                    {
                        if (_instances is not null && ElsaBrainCellBridgeService.IsBrainCellRun(run.State))
                        {
                            var ancestry = await ElsaBrainCellBridgeService.InspectAncestryAsync(_instances, run.State, run.LockToken).ConfigureAwait(false);
                            if (ancestry.Outcome is ElsaBrainCellBridgeService.AncestryOutcome.CancelRequested
                                or ElsaBrainCellBridgeService.AncestryOutcome.AncestorEnded)
                            {
                                return new WorkflowExecutionResult(workflowInstanceId, run.State.Status, run.State.SubStatus,
                                    Array.Empty<Elsa.Workflows.Models.Bookmark>(), run.State.Incidents, null, run.State.Output);
                            }
                            if (ancestry.Outcome is ElsaBrainCellBridgeService.AncestryOutcome.Unresolved
                                or ElsaBrainCellBridgeService.AncestryOutcome.MissingParent)
                                throw new InvalidOperationException("Workflow ancestry could not be verified; the resume must be tried again.");
                        }

                        if (run.State.Status == WorkflowStatus.Finished
                            || !run.State.Bookmarks.Any(b => string.Equals(b.Id, bookmarkId, StringComparison.Ordinal)))
                        {
                            return new WorkflowExecutionResult(workflowInstanceId, run.State.Status, run.State.SubStatus,
                                Array.Empty<Elsa.Workflows.Models.Bookmark>(), run.State.Incidents, null, run.State.Output);
                        }
                        if (!ResumeGuard.IsResumable(run.State, bookmarkId!))
                            throw new BrainRunDeferredException(workflowInstanceId, BrainRunDeferKind.Deferred);
                        await EnsureBrainDelayDueAsync(run.State, bookmarkId!, _claimFence, run.LockToken).ConfigureAwait(false);
                    }

                    // Execute directly against _inner (never re-entering the decorator -> never double-locking).
                    var result = await _inner.ResumeWorkflowAsync(workflowInstanceId, options).ConfigureAwait(false);
                    await SyncInMemoryDueAtAsync(run.Client, workflowInstanceId, run.LockToken).ConfigureAwait(false);
                    return result;
                },
                _claimFence,
                bookmarks: null,
                _brainCellOptions,
                _readiness,
                _flowState,
                pruneOrphans: false,
                instances: _instances).ConfigureAwait(false);
        }
        catch (StoredClaimBlockedByCancelException ex) when (ex.HighestMarkedId is not null)
        {
            return new WorkflowExecutionResult(workflowInstanceId, WorkflowStatus.Running, WorkflowSubStatus.Suspended,
                Array.Empty<Elsa.Workflows.Models.Bookmark>(), Array.Empty<Elsa.Workflows.Models.ActivityIncident>(), null, null);
        }
        catch (StoredClaimBlockedByCancelException)
        {
            throw new InvalidOperationException("Workflow ancestry could not be verified; the resume must be tried again.");
        }
    }

    public Task<ICollection<WorkflowExecutionResult>> ResumeWorkflowsAsync(string activityTypeName, object bookmarkPayload, TriggerWorkflowsOptions? options = null)
        => _inner.ResumeWorkflowsAsync(activityTypeName, bookmarkPayload, options);

    public Task<TriggerWorkflowsResult> TriggerWorkflowsAsync(string activityTypeName, object bookmarkPayload, TriggerWorkflowsOptions? options = null)
        => _inner.TriggerWorkflowsAsync(activityTypeName, bookmarkPayload, options);

    public async Task<WorkflowExecutionResult> ExecuteWorkflowAsync(WorkflowMatch match, ExecuteWorkflowParams? options = null)
    {
        if (match is not ResumableWorkflowMatch resumable || string.IsNullOrEmpty(resumable.WorkflowInstanceId))
            return await _inner.ExecuteWorkflowAsync(match, options).ConfigureAwait(false);

        var instanceId = resumable.WorkflowInstanceId;
        var ct = options?.CancellationToken ?? CancellationToken.None;
        var bookmarkId = resumable.BookmarkId ?? (match.Payload as StoredBookmark)?.Id;
        var hasBookmark = !string.IsNullOrEmpty(bookmarkId);

        try
        {
            return await WorkflowInstanceLock.EnterRunAsync(
                _distributedLocks, _localLocks, _inner, instanceId, _lockTimeout, ct,
                async run =>
                {
                    if (run.State is null)
                    {
                        if (hasBookmark)
                            throw new InvalidOperationException("The saved workflow state could not be read; the resume must be tried again.");
                        return await _inner.ExecuteWorkflowAsync(match, options).ConfigureAwait(false);
                    }

                    if (hasBookmark)
                    {
                        if (_instances is not null && ElsaBrainCellBridgeService.IsBrainCellRun(run.State))
                        {
                            var ancestry = await ElsaBrainCellBridgeService.InspectAncestryAsync(_instances, run.State, run.LockToken).ConfigureAwait(false);
                            if (ancestry.Outcome is ElsaBrainCellBridgeService.AncestryOutcome.CancelRequested
                                or ElsaBrainCellBridgeService.AncestryOutcome.AncestorEnded)
                            {
                                return new WorkflowExecutionResult(instanceId, run.State.Status, run.State.SubStatus,
                                    Array.Empty<Elsa.Workflows.Models.Bookmark>(), run.State.Incidents, null, run.State.Output);
                            }
                            if (ancestry.Outcome is ElsaBrainCellBridgeService.AncestryOutcome.Unresolved
                                or ElsaBrainCellBridgeService.AncestryOutcome.MissingParent)
                                throw new InvalidOperationException("Workflow ancestry could not be verified; the resume must be tried again.");
                        }

                        if (run.State.Status == WorkflowStatus.Finished
                            || !run.State.Bookmarks.Any(b => string.Equals(b.Id, bookmarkId, StringComparison.Ordinal)))
                        {
                            return new WorkflowExecutionResult(instanceId, run.State.Status, run.State.SubStatus,
                                Array.Empty<Elsa.Workflows.Models.Bookmark>(), run.State.Incidents, null, run.State.Output);
                        }
                        if (!ResumeGuard.IsResumable(run.State, bookmarkId!))
                            throw new BrainRunDeferredException(instanceId, BrainRunDeferKind.Deferred);
                        await EnsureBrainDelayDueAsync(run.State, bookmarkId!, _claimFence, run.LockToken).ConfigureAwait(false);
                    }

                    var result = await _inner.ExecuteWorkflowAsync(match, options).ConfigureAwait(false);
                    await SyncInMemoryDueAtAsync(run.Client, instanceId, run.LockToken).ConfigureAwait(false);
                    return result;
                },
                _claimFence,
                bookmarks: null,
                _brainCellOptions,
                _readiness,
                _flowState,
                pruneOrphans: false,
                instances: _instances).ConfigureAwait(false);
        }
        catch (StoredClaimBlockedByCancelException ex) when (ex.HighestMarkedId is not null)
        {
            return new WorkflowExecutionResult(instanceId, WorkflowStatus.Running, WorkflowSubStatus.Suspended,
                Array.Empty<Elsa.Workflows.Models.Bookmark>(), Array.Empty<Elsa.Workflows.Models.ActivityIncident>(), null, null);
        }
        catch (StoredClaimBlockedByCancelException)
        {
            throw new InvalidOperationException("Workflow ancestry could not be verified; the resume must be tried again.");
        }
    }

    public Task<CancellationResult> CancelWorkflowAsync(string workflowInstanceId, CancellationToken cancellationToken = default)
        => WorkflowInstanceLock.EnterRunAsync(
            _distributedLocks, _localLocks, _inner, workflowInstanceId, _lockTimeout, cancellationToken,
            async run =>
            {
                var res = await _inner.CancelWorkflowAsync(workflowInstanceId, run.LockToken).ConfigureAwait(false);
                await SyncInMemoryDueAtAsync(run.Client, workflowInstanceId, run.LockToken).ConfigureAwait(false);
                return res;
            },
            _claimFence,
            bookmarks: null,
            _brainCellOptions,
            _readiness,
            _flowState,
            allowUnreadable: true,
            pruneOrphans: false);

    public Task<IEnumerable<WorkflowMatch>> FindWorkflowsAsync(WorkflowsFilter filter, CancellationToken cancellationToken = default)
        => _inner.FindWorkflowsAsync(filter, cancellationToken);

    public Task<WorkflowState?> ExportWorkflowStateAsync(string workflowInstanceId, CancellationToken cancellationToken = default)
        => _inner.ExportWorkflowStateAsync(workflowInstanceId, cancellationToken);

    public Task ImportWorkflowStateAsync(WorkflowState workflowState, CancellationToken cancellationToken = default)
        => WorkflowInstanceLock.EnterRunAsync(
            _distributedLocks, _localLocks, _inner, workflowState.Id, _lockTimeout, cancellationToken,
            async run =>
            {
                var isBrain = ElsaBrainCellBridgeService.IsBrainCellRun(workflowState)
                    || (run.State is not null && ElsaBrainCellBridgeService.IsBrainCellRun(run.State));
                if (isBrain)
                {
                    if (_claimFence is InMemoryRunClaimFence mem && run.State is not null)
                        mem.SyncStateFromStore(workflowState.Id, run.State);
                    throw new InvalidOperationException(
                        $"Brain workflow state for '{workflowState.Id}' may only be imported inside the run lock from a state exported in that same lock scope.");
                }
                await _inner.ImportWorkflowStateAsync(workflowState, run.LockToken).ConfigureAwait(false);
                return true;
            },
            _claimFence,
            bookmarks: null,
            _brainCellOptions,
            _readiness,
            _flowState,
            allowUnreadable: false,
            pruneOrphans: false);

    public Task UpdateBookmarkAsync(StoredBookmark bookmark, CancellationToken cancellationToken = default)
        => _inner.UpdateBookmarkAsync(bookmark, cancellationToken);

    public Task<long> CountRunningWorkflowsAsync(CountRunningWorkflowsRequest request, CancellationToken cancellationToken = default)
        => _inner.CountRunningWorkflowsAsync(request, cancellationToken);

    private async Task SyncInMemoryDueAtAsync(IWorkflowClient client, string instanceId, CancellationToken ct)
    {
        if (_claimFence is not InMemoryRunClaimFence) return;
        var lease = WorkflowRunClaimContext.CurrentLeaseFor(instanceId);
        if (lease is null) return;
        try
        {
            var after = await client.ExportStateAsync(ct).ConfigureAwait(false);
            await _claimFence.SyncDueAtAsync(instanceId, lease.Generation, WorkflowDelayDeadline.EarliestDueAt(after), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch { }
    }
}
#pragma warning restore CS0618

internal sealed class DistributedLockingWorkflowClient : IWorkflowClient
{
    private readonly IWorkflowClient _inner;
    private readonly IWorkflowRuntime _innerRuntime;
    private readonly IDistributedLockProvider? _distributedLocks;
    private readonly BrainCellInstanceLocks? _localLocks;
    private readonly TimeSpan _lockTimeout;
    private readonly IWorkflowScheduler? _workflowScheduler;
    private readonly TimeSpan _timeoutRescheduleDelay;
    private readonly ILogger? _logger;
    private readonly IRunClaimFence? _claimFence;
    private readonly BrainCellOptions? _brainCellOptions;
    private readonly WorkflowSeedReadiness? _readiness;
    private readonly BrainFlowStoreState? _flowState;
    private readonly IWorkflowInstanceStore? _instances;

    public DistributedLockingWorkflowClient(
        IWorkflowClient inner,
        IWorkflowRuntime innerRuntime,
        IDistributedLockProvider? distributedLocks,
        BrainCellInstanceLocks? localLocks,
        TimeSpan lockTimeout,
        IWorkflowScheduler? workflowScheduler = null,
        TimeSpan? timeoutRescheduleDelay = null,
        ILogger? logger = null,
        IRunClaimFence? claimFence = null,
        BrainCellOptions? brainCellOptions = null,
        WorkflowSeedReadiness? readiness = null,
        BrainFlowStoreState? flowState = null,
        IWorkflowInstanceStore? instances = null)
    {
        _inner = inner;
        _innerRuntime = innerRuntime;
        _distributedLocks = distributedLocks;
        _localLocks = localLocks;
        _lockTimeout = lockTimeout;
        _workflowScheduler = workflowScheduler;
        _timeoutRescheduleDelay = timeoutRescheduleDelay ?? WorkflowInstanceLock.DefaultTimeoutRescheduleDelay;
        _logger = logger;
        _claimFence = claimFence;
        _brainCellOptions = brainCellOptions;
        _readiness = readiness;
        _flowState = flowState;
        _instances = instances;
    }

    public string WorkflowInstanceId => _inner.WorkflowInstanceId;

    public Task<CreateWorkflowInstanceResponse> CreateInstanceAsync(
        CreateWorkflowInstanceRequest request,
        CancellationToken cancellationToken = default)
        => _inner.CreateInstanceAsync(request, cancellationToken);

    private RunWorkflowInstanceResponse NoOpResponse(WorkflowState state) => new()
    {
        WorkflowInstanceId = WorkflowInstanceId,
        Status = state.Status,
        SubStatus = state.SubStatus,
        Incidents = state.Incidents,
    };

    public async Task<RunWorkflowInstanceResponse> RunInstanceAsync(
        RunWorkflowInstanceRequest request,
        CancellationToken cancellationToken = default)
    {
        var hasBookmark = !string.IsNullOrEmpty(request?.BookmarkId);
        try
        {
            return await WorkflowInstanceLock.EnterRunAsync(
                _distributedLocks, _localLocks, _innerRuntime, WorkflowInstanceId, _lockTimeout, cancellationToken,
                async run =>
                {
                    if (run.State is null)
                    {
                        if (hasBookmark)
                            throw new InvalidOperationException("The saved workflow state could not be read; the resume must be tried again.");
                        var created = await _inner.RunInstanceAsync(request!, run.LockToken).ConfigureAwait(false);
                        await SyncInMemoryDueAtAsync(run.LockToken).ConfigureAwait(false);
                        return created;
                    }

                    if (hasBookmark)
                    {
                        if (_instances is not null && ElsaBrainCellBridgeService.IsBrainCellRun(run.State))
                        {
                            var ancestry = await ElsaBrainCellBridgeService.InspectAncestryAsync(_instances, run.State, run.LockToken).ConfigureAwait(false);
                            if (ancestry.Outcome is ElsaBrainCellBridgeService.AncestryOutcome.CancelRequested
                                or ElsaBrainCellBridgeService.AncestryOutcome.AncestorEnded)
                                return NoOpResponse(run.State);
                            if (ancestry.Outcome is ElsaBrainCellBridgeService.AncestryOutcome.Unresolved
                                or ElsaBrainCellBridgeService.AncestryOutcome.MissingParent)
                                throw new InvalidOperationException("Workflow ancestry could not be verified; the resume must be tried again.");
                        }

                        if (run.State.Status == WorkflowStatus.Finished
                            || !run.State.Bookmarks.Any(b => string.Equals(b.Id, request!.BookmarkId, StringComparison.Ordinal)))
                        {
                            return NoOpResponse(run.State);
                        }

                        if (!ResumeGuard.IsResumable(run.State, request!.BookmarkId!))
                            throw new BrainRunDeferredException(WorkflowInstanceId, BrainRunDeferKind.Deferred);
                        await DistributedLockingWorkflowRuntime.EnsureBrainDelayDueAsync(
                            run.State, request!.BookmarkId!, _claimFence, run.LockToken).ConfigureAwait(false);
                    }

                    var response = await _inner.RunInstanceAsync(request!, run.LockToken).ConfigureAwait(false);
                    await SyncInMemoryDueAtAsync(run.LockToken).ConfigureAwait(false);
                    return response;
                },
                _claimFence,
                bookmarks: null,
                _brainCellOptions,
                _readiness,
                _flowState,
                pruneOrphans: false,
                instances: _instances).ConfigureAwait(false);
        }
        catch (StoredClaimBlockedByCancelException ex) when (ex.HighestMarkedId is not null)
        {
            return new RunWorkflowInstanceResponse
            {
                WorkflowInstanceId = WorkflowInstanceId,
                Status = WorkflowStatus.Running,
                SubStatus = WorkflowSubStatus.Suspended,
            };
        }
        catch (StoredClaimBlockedByCancelException)
        {
            throw new InvalidOperationException("Workflow ancestry could not be verified; the resume must be tried again.");
        }
        catch (Exception ex) when (ex is WorkflowInstanceLockBusyException or TimeoutException && hasBookmark && _workflowScheduler is not null)
        {
            var retryAt = DateTimeOffset.UtcNow + _timeoutRescheduleDelay;
            var taskName = $"tamma-lock-retry:{WorkflowInstanceId}:{request!.BookmarkId}";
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
            async lockCt =>
            {
                var res = await _inner.CreateAndRunInstanceAsync(request, lockCt).ConfigureAwait(false);
                await SyncInMemoryDueAtAsync(lockCt).ConfigureAwait(false);
                return res;
            }, _claimFence, createClaimIfMissing: true);

    public Task CancelAsync(CancellationToken cancellationToken = default)
        => WorkflowInstanceLock.EnterRunAsync(
            _distributedLocks, _localLocks, _innerRuntime, WorkflowInstanceId, _lockTimeout, cancellationToken,
            async run =>
            {
                await _inner.CancelAsync(run.LockToken).ConfigureAwait(false);
                await SyncInMemoryDueAtAsync(run.LockToken).ConfigureAwait(false);
                return true;
            },
            _claimFence,
            bookmarks: null,
            _brainCellOptions,
            _readiness,
            _flowState,
            allowUnreadable: true,
            pruneOrphans: false);

    public Task<WorkflowState> ExportStateAsync(CancellationToken cancellationToken = default)
        => _inner.ExportStateAsync(cancellationToken);

    public Task ImportStateAsync(WorkflowState workflowState, CancellationToken cancellationToken = default)
        => WorkflowInstanceLock.EnterRunAsync(
            _distributedLocks, _localLocks, _innerRuntime, WorkflowInstanceId, _lockTimeout, cancellationToken,
            async run =>
            {
                var isBrain = ElsaBrainCellBridgeService.IsBrainCellRun(workflowState)
                    || (run.State is not null && ElsaBrainCellBridgeService.IsBrainCellRun(run.State));
                if (isBrain)
                {
                    if (_claimFence is InMemoryRunClaimFence mem && run.State is not null)
                        mem.SyncStateFromStore(WorkflowInstanceId, run.State);
                    throw new InvalidOperationException(
                        $"Brain workflow state for '{WorkflowInstanceId}' may only be imported inside the run lock from a state exported in that same lock scope.");
                }
                await _inner.ImportStateAsync(workflowState, run.LockToken).ConfigureAwait(false);
                return true;
            },
            _claimFence,
            bookmarks: null,
            _brainCellOptions,
            _readiness,
            _flowState,
            allowUnreadable: false,
            pruneOrphans: false);

    public Task<bool> InstanceExistsAsync(CancellationToken cancellationToken = default)
        => _inner.InstanceExistsAsync(cancellationToken);

    private async Task SyncInMemoryDueAtAsync(CancellationToken ct)
    {
        if (_claimFence is not InMemoryRunClaimFence) return;
        var lease = WorkflowRunClaimContext.CurrentLeaseFor(WorkflowInstanceId);
        if (lease is null) return;
        try
        {
            var after = await _inner.ExportStateAsync(ct).ConfigureAwait(false);
            await _claimFence.SyncDueAtAsync(WorkflowInstanceId, lease.Generation, WorkflowDelayDeadline.EarliestDueAt(after), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch { }
    }
}

/// <summary>
/// Decorates Elsa's <see cref="IWorkflowResumer"/> (used by <c>BookmarkQueueProcessor</c>) so a
/// stimulus from Elsa's resumer or bookmark queue never resumes a Brain run (Brain runs are
/// resumed exclusively by the Brain cell bridge, <c>SingleFireScheduler</c>, and
/// <c>BrainCellTakeover</c>). Non-Brain (ADL) filters pass straight through to Elsa's inner
/// resumer untouched with its filter lock. Brain vs non-Brain is decided directly from
/// <see cref="StoredBookmark"/> metadata without loading workflow instances.
/// </summary>
public sealed class DeferredSafeWorkflowResumer(
    IWorkflowResumer inner,
    IBookmarkStore bookmarks,
    IStimulusHasher hasher) : IWorkflowResumer
{
    private const string BrainBookmarkNamePrefix = "tamma-brain-";
    private const string BrainActivityTypePrefix = "Tamma.BrainCell.";

    /// <summary>Identifies bookmarks owned by Brain cell activities without loading workflow instances.</summary>
    internal static bool IsBrainBookmark(StoredBookmark bm)
        => (bm.Name is not null && bm.Name.StartsWith(BrainBookmarkNamePrefix, StringComparison.Ordinal))
           || (bm.Metadata is not null && bm.Metadata.ContainsKey(Tamma.Activities.BrainCell.BrainCellClockExtensions.BrainBookmarkMetadataKey));

    public Task<IEnumerable<RunWorkflowInstanceResponse>> ResumeAsync<TActivity>(
        object stimulus, ResumeBookmarkOptions? options = null, CancellationToken cancellationToken = default)
        where TActivity : IActivity
        => ResumeAsync<TActivity>(stimulus, workflowInstanceId: null, options, cancellationToken);

    public Task<IEnumerable<RunWorkflowInstanceResponse>> ResumeAsync<TActivity>(
        object stimulus, string? workflowInstanceId, ResumeBookmarkOptions? options = null, CancellationToken cancellationToken = default)
        where TActivity : IActivity
    {
        var name = ActivityTypeNameHelper.GenerateTypeName<TActivity>();
        if (name.StartsWith(BrainActivityTypePrefix, StringComparison.Ordinal))
            return Task.FromResult<IEnumerable<RunWorkflowInstanceResponse>>(Array.Empty<RunWorkflowInstanceResponse>());

        var hash = hasher.Hash(name, stimulus);
        var filter = new BookmarkFilter
        {
            Name = name,
            Hash = hash,
            WorkflowInstanceId = workflowInstanceId,
        };
        return ResumeAsync(filter, options, cancellationToken);
    }

    public async Task<RunWorkflowInstanceResponse?> ResumeAsync<TActivity>(
        string bookmarkId, ResumeBookmarkOptions? options = null, CancellationToken cancellationToken = default)
        where TActivity : IActivity
    {
        var name = ActivityTypeNameHelper.GenerateTypeName<TActivity>();
        if (name.StartsWith(BrainActivityTypePrefix, StringComparison.Ordinal))
            return null;
        if (await IsBrainBookmarkIdAsync(bookmarkId, cancellationToken).ConfigureAwait(false))
            return null;
        return await inner.ResumeAsync<TActivity>(bookmarkId, options, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RunWorkflowInstanceResponse?> ResumeAsync(
        string bookmarkId, IDictionary<string, object> input, CancellationToken cancellationToken = default)
    {
        if (await IsBrainBookmarkIdAsync(bookmarkId, cancellationToken).ConfigureAwait(false))
            return null;
        return await inner.ResumeAsync(bookmarkId, input, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IEnumerable<RunWorkflowInstanceResponse>> ResumeAsync(
        ResumeBookmarkRequest request, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrEmpty(request.BookmarkId)
            && await IsBrainBookmarkIdAsync(request.BookmarkId, cancellationToken).ConfigureAwait(false))
            return Array.Empty<RunWorkflowInstanceResponse>();
        return await inner.ResumeAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IEnumerable<RunWorkflowInstanceResponse>> ResumeAsync(
        BookmarkFilter filter, ResumeBookmarkOptions? options = null, CancellationToken cancellationToken = default)
    {
        var matches = (await bookmarks.FindManyAsync(filter, cancellationToken).ConfigureAwait(false)).ToList();
        if (matches.Count == 0)
            return await inner.ResumeAsync(filter, options, cancellationToken).ConfigureAwait(false);

        var hasBrain = false;
        var nonBrain = new List<StoredBookmark>(matches.Count);
        foreach (var bm in matches)
        {
            if (IsBrainBookmark(bm)) hasBrain = true;
            else nonBrain.Add(bm);
        }

        if (!hasBrain)
            return await inner.ResumeAsync(filter, options, cancellationToken).ConfigureAwait(false);

        if (nonBrain.Count == 0)
            return Array.Empty<RunWorkflowInstanceResponse>();

        var results = new List<RunWorkflowInstanceResponse>();
        foreach (var bm in nonBrain)
        {
            var singleFilter = new BookmarkFilter
            {
                BookmarkId = bm.Id,
                WorkflowInstanceId = bm.WorkflowInstanceId,
            };
            var resumed = await inner.ResumeAsync(singleFilter, options, cancellationToken).ConfigureAwait(false);
            results.AddRange(resumed);
        }
        return results;
    }

    private async Task<bool> IsBrainBookmarkIdAsync(string bookmarkId, CancellationToken ct)
    {
        var bm = await bookmarks.FindAsync(new BookmarkFilter { BookmarkId = bookmarkId }, ct).ConfigureAwait(false);
        return bm is not null && IsBrainBookmark(bm);
    }
}

public static class DeferredSafeWorkflowResumerExtensions
{
    /// <summary>Wraps Elsa's <see cref="IWorkflowResumer"/> with <see cref="DeferredSafeWorkflowResumer"/>.</summary>
    public static IServiceCollection DecorateWorkflowResumerForBrainCell(this IServiceCollection services)
    {
        var descriptor = services.LastOrDefault(d => d.ServiceType == typeof(IWorkflowResumer));
        if (descriptor is null) return services;
        services.Remove(descriptor);
        services.Add(new ServiceDescriptor(typeof(IWorkflowResumer), sp =>
        {
            var inner = descriptor switch
            {
                { ImplementationInstance: IWorkflowResumer i } => i,
                { ImplementationFactory: { } f } => (IWorkflowResumer)f(sp),
                { ImplementationType: { } t } => (IWorkflowResumer)ActivatorUtilities.CreateInstance(sp, t),
                _ => throw new InvalidOperationException("IWorkflowResumer descriptor has no resolvable implementation."),
            };
            return new DeferredSafeWorkflowResumer(
                inner,
                sp.GetRequiredService<IBookmarkStore>(),
                sp.GetRequiredService<IStimulusHasher>());
        }, descriptor.Lifetime));
        return services;
    }
}
