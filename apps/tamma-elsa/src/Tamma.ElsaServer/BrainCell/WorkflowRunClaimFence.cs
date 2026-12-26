using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elsa.Common;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.Runtime.Requests;
using Elsa.Workflows.State;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Core;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Thrown when a workflow run's durable claim generation changed (or its lock was lost)
/// before a write committed, preventing a fenced-out cell from saving stale state,
/// bookmarks, child runs, or events after another owner took over.
/// </summary>
public sealed class RunClaimLostException : Exception
{
    public string InstanceId { get; }
    public long ExpectedGeneration { get; }
    public long? ActualGeneration { get; }

    public RunClaimLostException(string instanceId, long expectedGeneration, long? actualGeneration = null)
        : base($"Claim lost for workflow instance '{instanceId}' (expected generation {expectedGeneration}, actual {actualGeneration?.ToString() ?? "missing"}). Expect another owner.")
    {
        InstanceId = instanceId;
        ExpectedGeneration = expectedGeneration;
        ActualGeneration = actualGeneration;
    }
}

/// <summary>Result of acquiring a durable claim generation for an instance.</summary>
/// <param name="Generation">The new monotonic generation owned by this caller.</param>
/// <param name="PreviousClaimedBookmarkId">
/// The bookmark id last durably claimed by a fenced cell (and not yet committed to state), or <c>null</c>.
/// </param>
/// <param name="PreviousClaimedInputJson">
/// Canonical JSON of the first accepted input stored with <paramref name="PreviousClaimedBookmarkId"/>,
/// or <c>null</c>. Never logged or returned in health output.
/// </param>
public sealed record RunClaimAcquisition(
    long Generation,
    string? PreviousClaimedBookmarkId,
    string? PreviousClaimedInputJson = null);

/// <summary>Outcome of atomically claiming a bookmark row together with its accepted input.</summary>
public enum BookmarkClaimOutcome
{
    /// <summary>Deleted 1 bookmark row and stored (bookmarkId, inputJson) in the claim row atomically.</summary>
    ClaimedFresh,
    /// <summary>0 bookmark rows deleted, and the claim row already holds the first accepted input for this bookmark.</summary>
    ReplayedStoredClaim,
    /// <summary>0 bookmark rows deleted and no prior claim existed, accepted because unclaimed-resume recovery is enabled.</summary>
    ClaimedUnclaimedRecovery,
    /// <summary>0 bookmark rows deleted and no stored claim exists for this bookmark.</summary>
    NotClaimed,
}

/// <summary>Result of <see cref="IRunClaimFence.TryClaimBookmarkAsync"/>.</summary>
public sealed record BookmarkClaimResult(
    BookmarkClaimOutcome Outcome,
    string? StoredInputJson = null);

/// <summary>One active durable claim held by the current async execution flow.</summary>
public sealed record RunClaimLease(
    string InstanceId,
    long Generation,
    CancellationToken LostToken,
    IRunClaimFence Fence,
    string? PreviousClaimedBookmarkId = null,
    string? PreviousClaimedInputJson = null);

/// <summary>
/// Durable monotonic per-instance claim fence. Every lock acquisition for
/// <c>workflow-instance:{id}</c> increments an existing instance's generation (without creating
/// rows for unknown ids); bookmark claim deletes the bookmark row and records the first accepted
/// input in one database transaction; every subsequent state/bookmark/child/delete/event
/// operation checks that generation so an older owner whose lock dropped cannot overwrite,
/// resurrect, or duplicate work after a new owner took over.
/// </summary>
public interface IRunClaimFence
{
    bool IsReady { get; }
    string? FailureReason { get; }
    Task EnsureSchemaAsync(CancellationToken ct = default);

    /// <summary>Waits until startup schema initialization has completed.</summary>
    Task WaitUntilReadyAsync(CancellationToken ct = default) => Task.CompletedTask;
    Task<RunClaimAcquisition?> AcquireAsync(string instanceId, bool createIfMissing, CancellationToken ct);
    Task<BookmarkClaimResult> TryClaimBookmarkAsync(
        string instanceId,
        long generation,
        string bookmarkId,
        string inputJson,
        bool allowUnclaimedRecovery,
        Func<CancellationToken, Task<bool>>? deleteBookmarkFallback,
        CancellationToken ct);
    Task ClearBookmarkClaimAsync(string instanceId, long generation, CancellationToken ct);
    Task<bool> IsCurrentAsync(string instanceId, long generation, CancellationToken ct);
    Task<int> PruneExpiredTombstonesAsync(DateTimeOffset olderThan, CancellationToken ct);

    /// <summary>
    /// Returns the subset of <paramref name="instanceIds"/> that currently hold a durably claimed
    /// bookmark awaiting state save. Read-only; acquires no instance lock.
    /// </summary>
    Task<IReadOnlySet<string>> FindPendingClaimIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
        => Task.FromResult<IReadOnlySet<string>>(ImmutableHashSet<string>.Empty);

    /// <summary>
    /// Reads all running (and unfinished half-cancelled) workflow instances plus any finished
    /// <c>for_each</c> children referenced by running parents together with their pending claim
    /// flags in ONE consistent read-only snapshot, in bounded batches, without schema work or locks.
    /// </summary>
    Task<RunningInstanceSnapshot> ReadRunningSnapshotAsync(
        IWorkflowInstanceStore instances,
        IWorkflowStateSerializer? serializer,
        ICompressionCodecResolver? compressionResolver,
        CancellationToken ct)
        => ReadRunningSnapshotFallbackAsync(this, instances, ct);

    /// <summary>
    /// Reads one page of instance ids ordered strictly by <c>("UpdatedAt", "Id")</c> in the database
    /// after <paramref name="afterCursor"/> and at or before <paramref name="atMostCursor"/>.
    /// Returns <c>null</c> when the fence does not back a SQL store.
    /// </summary>
    Task<IReadOnlyList<(string Id, DateTimeOffset UpdatedAt)>?> ReadOrderedSweepPageAsync(
        WorkflowStatus status,
        WorkflowSubStatus? subStatus,
        DateTimeOffset? beforeUpdatedAt,
        (DateTimeOffset UpdatedAt, string Id)? afterCursor,
        (DateTimeOffset UpdatedAt, string Id)? atMostCursor,
        int take,
        CancellationToken ct)
        => Task.FromResult<IReadOnlyList<(string Id, DateTimeOffset UpdatedAt)>?>(null);

    /// <summary>
    /// Reads the upper bound <c>("UpdatedAt", "Id")</c> key for a new sweep round and, when
    /// <paramref name="pickOffset"/> is provided, picks a starting cursor within that bounded range.
    /// Returns <c>(false, null, null)</c> when the fence does not back a SQL store.
    /// </summary>
    Task<(bool Supported, (DateTimeOffset UpdatedAt, string Id)? UpperBound, (DateTimeOffset UpdatedAt, string Id)? StartAfter)>
        ReadSweepRoundBoundsAsync(
            WorkflowStatus status,
            WorkflowSubStatus? subStatus,
            DateTimeOffset? beforeUpdatedAt,
            Func<int, int>? pickOffset,
            CancellationToken ct)
        => Task.FromResult<(bool, (DateTimeOffset, string)?, (DateTimeOffset, string)?)>((false, null, null));

    /// <summary>
    /// Reads the requested <paramref name="instanceIds"/> (and their referenced child ids) together
    /// with their pending claim flags in ONE consistent read-only snapshot.
    /// </summary>
    Task<RunningInstanceSnapshot> ReadInstancesSnapshotByIdsAsync(
        IReadOnlyCollection<string> instanceIds,
        IWorkflowInstanceStore instances,
        IWorkflowStateSerializer? serializer,
        ICompressionCodecResolver? compressionResolver,
        CancellationToken ct)
        => ReadInstancesSnapshotByIdsFallbackAsync(this, instanceIds, instances, ct);

    internal static async Task<RunningInstanceSnapshot> ReadRunningSnapshotFallbackAsync(
        IRunClaimFence fence,
        IWorkflowInstanceStore instances,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!fence.IsReady)
            throw new ListSnapshotUnavailableException("claim_fence_not_ready");

        try
        {
            var all = (await instances.FindManyAsync(new WorkflowInstanceFilter(), ct).ConfigureAwait(false)).ToList();
            var byId = new Dictionary<string, WorkflowInstance>(all.Count, StringComparer.Ordinal);
            var unreadable = new List<UnreadableRowInfo>();
            var unreadableIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var inst in all)
            {
                if (inst.Status == WorkflowStatus.Running
                    || (inst.Status == WorkflowStatus.Finished && inst.SubStatus == WorkflowSubStatus.Cancelled
                        && (inst.WorkflowState is null
                            || (!string.IsNullOrEmpty(inst.WorkflowState.Id) && !string.Equals(inst.WorkflowState.Id, inst.Id, StringComparison.Ordinal))
                            || ElsaBrainCellBridgeService.IsHalfCancelled(inst.WorkflowState))))
                {
                    AddValidatedInstance(inst, byId, unreadable, unreadableIds);
                }
            }

            var missingChildren = CollectMissingDirectiveChildIds(byId);
            if (missingChildren.Count > 0)
            {
                var missingSet = missingChildren.ToHashSet(StringComparer.Ordinal);
                foreach (var extra in all)
                {
                    if (missingSet.Contains(extra.Id))
                        AddValidatedInstance(extra, byId, unreadable, unreadableIds);
                }
            }

            var pending = await fence.FindPendingClaimIdsAsync(byId.Keys, ct).ConfigureAwait(false);
            return new RunningInstanceSnapshot(byId, pending, unreadable);
        }
        catch (ListSnapshotUnavailableException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            throw new ListSnapshotUnavailableException($"storage_error:{ex.GetType().Name}");
        }
    }

    internal static async Task<RunningInstanceSnapshot> ReadInstancesSnapshotByIdsFallbackAsync(
        IRunClaimFence fence,
        IReadOnlyCollection<string> instanceIds,
        IWorkflowInstanceStore instances,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!fence.IsReady)
            throw new ListSnapshotUnavailableException("claim_fence_not_ready");
        if (instanceIds.Count == 0)
            return new RunningInstanceSnapshot(
                ImmutableDictionary<string, WorkflowInstance>.Empty,
                ImmutableHashSet<string>.Empty,
                Array.Empty<UnreadableRowInfo>());

        try
        {
            var byId = new Dictionary<string, WorkflowInstance>(instanceIds.Count, StringComparer.Ordinal);
            var unreadable = new List<UnreadableRowInfo>();
            var unreadableIds = new HashSet<string>(StringComparer.Ordinal);
            var frontier = instanceIds.Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
            while (frontier.Count > 0)
            {
                var found = (await instances.FindManyAsync(new WorkflowInstanceFilter { Ids = frontier }, ct).ConfigureAwait(false)).ToList();
                var next = new List<string>();
                foreach (var inst in found)
                {
                    AddValidatedInstance(inst, byId, unreadable, unreadableIds);
                    foreach (var cid in CollectChildDirectiveIds(inst))
                    {
                        if (!byId.ContainsKey(cid) && !frontier.Contains(cid, StringComparer.Ordinal) && !next.Contains(cid, StringComparer.Ordinal))
                            next.Add(cid);
                    }
                }
                frontier = next;
            }

            var pending = await fence.FindPendingClaimIdsAsync(byId.Keys, ct).ConfigureAwait(false);
            return new RunningInstanceSnapshot(byId, pending, unreadable);
        }
        catch (ListSnapshotUnavailableException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            throw new ListSnapshotUnavailableException($"storage_error:{ex.GetType().Name}");
        }
    }

    internal static void AddValidatedInstance(
        WorkflowInstance inst,
        Dictionary<string, WorkflowInstance> byId,
        List<UnreadableRowInfo> unreadable,
        HashSet<string>? unreadableIds = null)
    {
        if (inst.WorkflowState is null
            || inst.WorkflowState.Properties is null
            || (!string.IsNullOrEmpty(inst.WorkflowState.Id) && !string.Equals(inst.WorkflowState.Id, inst.Id, StringComparison.Ordinal)))
        {
            // Ownership is only trusted from metadata separate from the unreadable payload (e.g. a dedicated owner index).
            if (unreadableIds is null || unreadableIds.Add(inst.Id))
                unreadable.Add(new UnreadableRowInfo(inst.Id, ObservedTenantId: null));
            return;
        }
        byId[inst.Id] = inst;
    }

    internal static IEnumerable<string> CollectChildDirectiveIds(WorkflowInstance inst)
    {
        if (inst.Status != WorkflowStatus.Running || inst.WorkflowState?.Properties is null)
            yield break;
        if (!inst.WorkflowState.Properties.TryGetValue(DesktopStepMailbox.DirectiveProperty, out var raw))
            yield break;
        DesktopStepDirective? dir;
        try { dir = DesktopStepMailbox.Read(raw); }
        catch (JsonException) { yield break; }
        if (dir?.ChildInstanceIds is not { Count: > 0 } childIds)
            yield break;
        foreach (var cid in childIds)
        {
            if (!string.IsNullOrEmpty(cid))
                yield return cid;
        }
    }

    internal static List<string> CollectMissingDirectiveChildIds(IReadOnlyDictionary<string, WorkflowInstance> byId)
    {
        HashSet<string>? missing = null;
        foreach (var inst in byId.Values)
        {
            foreach (var cid in CollectChildDirectiveIds(inst))
            {
                if (!byId.ContainsKey(cid))
                {
                    missing ??= new HashSet<string>(StringComparer.Ordinal);
                    missing.Add(cid);
                }
            }
        }
        return missing is null ? new List<string>() : missing.ToList();
    }
}

/// <summary>Thrown when a list snapshot cannot be read safely (e.g. fence not ready or serializer missing).</summary>
public sealed class ListSnapshotUnavailableException(string reason) : Exception($"List snapshot unavailable: {reason}")
{
    public string Reason { get; } = reason;
}

/// <summary>Metadata for a database row whose state could not be decoded or whose embedded id mismatched the row id.</summary>
public sealed record UnreadableRowInfo(string RowId, string? ObservedTenantId);

/// <summary>Fixed diagnostic event and counter for unreadable rows seen during list snapshots.</summary>
public static class BrainCellListDiagnostics
{
    public static readonly Microsoft.Extensions.Logging.EventId UnreadableRowEvent = new(92301, "BrainCellListRowUnreadable");
    private static long _unreadableRowCount;
    public static long UnreadableRowCount => Volatile.Read(ref _unreadableRowCount);
    public static void RecordUnreadableRow() => Interlocked.Increment(ref _unreadableRowCount);
}

/// <summary>
/// Point-in-time read-only snapshot of workflow instances paired with the subset that currently hold
/// a pending bookmark claim plus any unreadable rows observed in the snapshot.
/// </summary>
public sealed record RunningInstanceSnapshot(
    IReadOnlyDictionary<string, WorkflowInstance> InstancesById,
    IReadOnlySet<string> PendingClaimIds,
    IReadOnlyList<UnreadableRowInfo> UnreadableRows);

/// <summary>Ambient stack of active <see cref="RunClaimLease"/>s on the current async flow.</summary>
public static class WorkflowRunClaimContext
{
    private static readonly AsyncLocal<ImmutableStack<RunClaimLease>?> Leases = new();

    public static IReadOnlyList<RunClaimLease> CurrentLeases
        => Leases.Value is { IsEmpty: false } stack ? stack.ToArray() : Array.Empty<RunClaimLease>();

    public static RunClaimLease? CurrentLeaseFor(string instanceId)
    {
        if (Leases.Value is not { IsEmpty: false } stack) return null;
        foreach (var lease in stack)
            if (string.Equals(lease.InstanceId, instanceId, StringComparison.Ordinal))
                return lease;
        return null;
    }

    public static bool IsAnyLeaseLost
    {
        get
        {
            if (Leases.Value is not { IsEmpty: false } stack) return false;
            foreach (var lease in stack)
                if (lease.LostToken.IsCancellationRequested) return true;
            return false;
        }
    }

    /// <summary>
    /// Pushes <paramref name="lease"/> onto the ambient stack and arms
    /// <see cref="EventPersistenceMiddleware.FlushFence"/> so remote DCB event drains check
    /// the lease before sending.
    /// </summary>
    public static IDisposable Push(RunClaimLease lease)
    {
        var previous = Leases.Value;
        var previousEventFence = EventPersistenceMiddleware.FlushFence.Value;
        var next = (previous ?? ImmutableStack<RunClaimLease>.Empty).Push(lease);
        Leases.Value = next;
        EventPersistenceMiddleware.FlushFence.Value = VerifyCurrentAsync;
        return new Scope(previous, previousEventFence);
    }

    public static async Task<bool> VerifyCurrentAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var current = CurrentLeases;
        if (current.Count == 0) return true;
        foreach (var lease in current)
        {
            if (lease.LostToken.IsCancellationRequested) return false;
            if (!await lease.Fence.IsCurrentAsync(lease.InstanceId, lease.Generation, ct).ConfigureAwait(false))
                return false;
        }
        return true;
    }

    public static async Task ThrowIfLostAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var current = CurrentLeases;
        if (current.Count == 0) return;
        foreach (var lease in current)
        {
            if (lease.LostToken.IsCancellationRequested)
                throw new RunClaimLostException(lease.InstanceId, lease.Generation);
            if (!await lease.Fence.IsCurrentAsync(lease.InstanceId, lease.Generation, ct).ConfigureAwait(false))
                throw new RunClaimLostException(lease.InstanceId, lease.Generation);
        }
    }

    private sealed class Scope(
        ImmutableStack<RunClaimLease>? previous,
        Func<CancellationToken, Task<bool>>? previousEventFence) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Leases.Value = previous;
            EventPersistenceMiddleware.FlushFence.Value = previousEventFence;
        }
    }
}

/// <summary>In-memory claim fence for single-process unit tests without PostgreSQL.</summary>
public sealed class InMemoryRunClaimFence : IRunClaimFence
{
    private sealed record Entry(long Generation, string? ClaimedBookmarkId, string? ClaimedInputJson, DateTimeOffset UpdatedAt);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private readonly Func<string, CancellationToken, Task<bool>>? _instanceExists;
    private long _mutationVersion;

    public InMemoryRunClaimFence(
        TimeProvider? time = null,
        Func<string, CancellationToken, Task<bool>>? instanceExists = null)
    {
        _time = time ?? TimeProvider.System;
        _instanceExists = instanceExists;
    }

    public bool IsReady => true;
    public string? FailureReason => null;
    public int Count => _entries.Count;
    public bool Contains(string instanceId) => _entries.ContainsKey(instanceId);
    public bool HasStoredInput(string instanceId) => _entries.TryGetValue(instanceId, out var e) && e.ClaimedInputJson is not null;

    internal void RemoveClaimsForTesting(IEnumerable<string> instanceIds)
    {
        foreach (var id in instanceIds) _entries.TryRemove(id, out _);
    }

    internal IReadOnlyCollection<string> ClaimIdsForTesting => _entries.Keys.ToList();

    public Task EnsureSchemaAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task WaitUntilReadyAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task<IReadOnlySet<string>> FindPendingClaimIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (instanceIds.Count == 0)
            return Task.FromResult<IReadOnlySet<string>>(ImmutableHashSet<string>.Empty);
        HashSet<string>? pending = null;
        foreach (var id in instanceIds)
        {
            if (_entries.TryGetValue(id, out var e) && !string.IsNullOrEmpty(e.ClaimedBookmarkId))
            {
                pending ??= new HashSet<string>(StringComparer.Ordinal);
                pending.Add(id);
            }
        }
        return Task.FromResult<IReadOnlySet<string>>(pending ?? (IReadOnlySet<string>)ImmutableHashSet<string>.Empty);
    }

    public async Task<RunningInstanceSnapshot> ReadRunningSnapshotAsync(
        IWorkflowInstanceStore instances,
        IWorkflowStateSerializer? serializer,
        ICompressionCodecResolver? compressionResolver,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            for (var attempt = 0; attempt < 8; attempt++)
            {
                var versionBefore = Volatile.Read(ref _mutationVersion);
                var all = (await instances.FindManyAsync(new WorkflowInstanceFilter(), ct).ConfigureAwait(false)).ToList();
                var byId = new Dictionary<string, WorkflowInstance>(all.Count, StringComparer.Ordinal);
                var unreadable = new List<UnreadableRowInfo>();
                var unreadableIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var inst in all)
                {
                    if (inst.Status == WorkflowStatus.Running
                        || (inst.Status == WorkflowStatus.Finished && inst.SubStatus == WorkflowSubStatus.Cancelled
                            && (inst.WorkflowState is null
                                || (!string.IsNullOrEmpty(inst.WorkflowState.Id) && !string.Equals(inst.WorkflowState.Id, inst.Id, StringComparison.Ordinal))
                                || ElsaBrainCellBridgeService.IsHalfCancelled(inst.WorkflowState))))
                    {
                        IRunClaimFence.AddValidatedInstance(inst, byId, unreadable, unreadableIds);
                    }
                }

                var missingChildren = IRunClaimFence.CollectMissingDirectiveChildIds(byId);
                if (missingChildren.Count > 0)
                {
                    var missingSet = missingChildren.ToHashSet(StringComparer.Ordinal);
                    foreach (var extra in all)
                    {
                        if (missingSet.Contains(extra.Id))
                            IRunClaimFence.AddValidatedInstance(extra, byId, unreadable, unreadableIds);
                    }
                }

                var pending = CollectPendingInMemory(byId.Keys);
                if (Volatile.Read(ref _mutationVersion) == versionBefore)
                    return new RunningInstanceSnapshot(byId, pending, unreadable);
            }

            return await IRunClaimFence.ReadRunningSnapshotFallbackAsync(this, instances, ct).ConfigureAwait(false);
        }
        catch (ListSnapshotUnavailableException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            throw new ListSnapshotUnavailableException($"storage_error:{ex.GetType().Name}");
        }
    }

    public async Task<RunningInstanceSnapshot> ReadInstancesSnapshotByIdsAsync(
        IReadOnlyCollection<string> instanceIds,
        IWorkflowInstanceStore instances,
        IWorkflowStateSerializer? serializer,
        ICompressionCodecResolver? compressionResolver,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (instanceIds.Count == 0)
            return new RunningInstanceSnapshot(
                ImmutableDictionary<string, WorkflowInstance>.Empty,
                ImmutableHashSet<string>.Empty,
                Array.Empty<UnreadableRowInfo>());

        try
        {
            for (var attempt = 0; attempt < 8; attempt++)
            {
                var versionBefore = Volatile.Read(ref _mutationVersion);
                var byId = new Dictionary<string, WorkflowInstance>(instanceIds.Count, StringComparer.Ordinal);
                var unreadable = new List<UnreadableRowInfo>();
                var unreadableIds = new HashSet<string>(StringComparer.Ordinal);
                var frontier = instanceIds.Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
                while (frontier.Count > 0)
                {
                    var found = (await instances.FindManyAsync(new WorkflowInstanceFilter { Ids = frontier }, ct).ConfigureAwait(false)).ToList();
                    var next = new List<string>();
                    foreach (var inst in found)
                    {
                        IRunClaimFence.AddValidatedInstance(inst, byId, unreadable, unreadableIds);
                        foreach (var cid in IRunClaimFence.CollectChildDirectiveIds(inst))
                        {
                            if (!byId.ContainsKey(cid) && !frontier.Contains(cid, StringComparer.Ordinal) && !next.Contains(cid, StringComparer.Ordinal))
                                next.Add(cid);
                        }
                    }
                    frontier = next;
                }

                var pending = CollectPendingInMemory(byId.Keys);
                if (Volatile.Read(ref _mutationVersion) == versionBefore)
                    return new RunningInstanceSnapshot(byId, pending, unreadable);
            }

            return await IRunClaimFence.ReadInstancesSnapshotByIdsFallbackAsync(this, instanceIds, instances, ct).ConfigureAwait(false);
        }
        catch (ListSnapshotUnavailableException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            throw new ListSnapshotUnavailableException($"storage_error:{ex.GetType().Name}");
        }
    }

    private IReadOnlySet<string> CollectPendingInMemory(IEnumerable<string> ids)
    {
        HashSet<string>? pending = null;
        foreach (var id in ids)
        {
            if (_entries.TryGetValue(id, out var e) && !string.IsNullOrEmpty(e.ClaimedBookmarkId))
            {
                pending ??= new HashSet<string>(StringComparer.Ordinal);
                pending.Add(id);
            }
        }
        return pending ?? (IReadOnlySet<string>)ImmutableHashSet<string>.Empty;
    }

    public async Task<RunClaimAcquisition?> AcquireAsync(string instanceId, bool createIfMissing, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!createIfMissing && !_entries.ContainsKey(instanceId) && _instanceExists is not null)
        {
            if (!await _instanceExists(instanceId, ct).ConfigureAwait(false))
                return null;
        }

        string? prevBookmark = null;
        string? prevInput = null;
        var now = _time.GetUtcNow();
        var updated = _entries.AddOrUpdate(
            instanceId,
            _ =>
            {
                prevBookmark = null;
                prevInput = null;
                return new Entry(1, null, null, now);
            },
            (_, current) =>
            {
                prevBookmark = current.ClaimedBookmarkId;
                prevInput = current.ClaimedInputJson;
                return current with { Generation = current.Generation + 1, UpdatedAt = now };
            });
        return new RunClaimAcquisition(updated.Generation, prevBookmark, prevInput);
    }

    public async Task<BookmarkClaimResult> TryClaimBookmarkAsync(
        string instanceId,
        long generation,
        string bookmarkId,
        string inputJson,
        bool allowUnclaimedRecovery,
        Func<CancellationToken, Task<bool>>? deleteBookmarkFallback,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_entries.TryGetValue(instanceId, out var current) || current.Generation != generation)
            throw new RunClaimLostException(instanceId, generation, current?.Generation);

        var deleted = deleteBookmarkFallback is not null && await deleteBookmarkFallback(ct).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        while (true)
        {
            if (!_entries.TryGetValue(instanceId, out current) || current.Generation != generation)
                throw new RunClaimLostException(instanceId, generation, current?.Generation);

            if (deleted)
            {
                var next = current with { ClaimedBookmarkId = bookmarkId, ClaimedInputJson = inputJson, UpdatedAt = now };
                if (_entries.TryUpdate(instanceId, next, current))
                {
                    Interlocked.Increment(ref _mutationVersion);
                    return new BookmarkClaimResult(BookmarkClaimOutcome.ClaimedFresh, inputJson);
                }
                continue;
            }

            if (string.Equals(current.ClaimedBookmarkId, bookmarkId, StringComparison.Ordinal)
                && current.ClaimedInputJson is not null)
            {
                return new BookmarkClaimResult(BookmarkClaimOutcome.ReplayedStoredClaim, current.ClaimedInputJson);
            }

            if (allowUnclaimedRecovery)
            {
                var next = current with { ClaimedBookmarkId = bookmarkId, ClaimedInputJson = inputJson, UpdatedAt = now };
                if (_entries.TryUpdate(instanceId, next, current))
                {
                    Interlocked.Increment(ref _mutationVersion);
                    return new BookmarkClaimResult(BookmarkClaimOutcome.ClaimedUnclaimedRecovery, inputJson);
                }
                continue;
            }

            return new BookmarkClaimResult(BookmarkClaimOutcome.NotClaimed);
        }
    }

    public Task ClearBookmarkClaimAsync(string instanceId, long generation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var now = _time.GetUtcNow();
        while (_entries.TryGetValue(instanceId, out var current) && current.Generation == generation)
        {
            var next = current with { ClaimedBookmarkId = null, ClaimedInputJson = null, UpdatedAt = now };
            if (_entries.TryUpdate(instanceId, next, current))
            {
                Interlocked.Increment(ref _mutationVersion);
                break;
            }
        }
        return Task.CompletedTask;
    }

    public Task<bool> IsCurrentAsync(string instanceId, long generation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(_entries.TryGetValue(instanceId, out var current) && current.Generation == generation);
    }

    public async Task<int> PruneExpiredTombstonesAsync(DateTimeOffset olderThan, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var pruned = 0;
        foreach (var (id, entry) in _entries.ToArray())
        {
            ct.ThrowIfCancellationRequested();
            if (entry.UpdatedAt >= olderThan) continue;
            if (_instanceExists is not null && await _instanceExists(id, ct).ConfigureAwait(false)) continue;
            if (_entries.TryRemove(new KeyValuePair<string, Entry>(id, entry)))
                pruned++;
        }
        return pruned;
    }
}

/// <summary>
/// PostgreSQL durable claim fence stored in <c>"Elsa"."tamma_brain_run_claims"</c> — the same
/// schema and connection role used by Elsa's own EF Core migrations (<c>ConnectionStrings:DefaultConnection</c>),
/// so no privilege on <c>public</c> is ever needed. Elsa's migrations only manage Elsa's own
/// PascalCase tables tracked in <c>"Elsa"."__EFMigrationsHistory"</c> and ignore extra tables;
/// rolling back to an older cell image leaves this table untouched and harmless.
///
/// <para>Schema creation runs once at startup under a cross-cell PostgreSQL advisory lock
/// (<see cref="SchemaLockName"/>) after first checking <c>information_schema.tables</c> (so an
/// already-created table requires no <c>CREATE</c> privilege at all). If schema initialization
/// fails, <see cref="IsReady"/> stays <c>false</c> and health checks stay 503.</para>
///
/// <para>Every EF Core save/delete runs <c>SELECT instance_id, generation FROM
/// "Elsa"."tamma_brain_run_claims" WHERE instance_id = ANY(@ids) ORDER BY instance_id FOR UPDATE</c>
/// inside the exact same PostgreSQL transaction: if another cell bumped the generation first,
/// the write aborts with <see cref="RunClaimLostException"/>; if this write entered its
/// transaction first, a competing cell's generation bump blocks on the row lock until this
/// commit finishes, after which the competing cell reads the committed state.</para>
/// </summary>
public sealed class PostgresRunClaimFence : IRunClaimFence
{
    public const string DefaultSchema = "Elsa";
    /// <summary>The id of the row the start-up check writes and rolls back. Never a run.</summary>
    public const string ProbeInstanceId = "__tamma_claim_probe__";

    public const string TableName = "tamma_brain_run_claims";
    public const string SchemaLockName = "tamma:brain-cell:claim-schema";

    /// <summary>
    /// Minimum age of a tombstone row (whose workflow instance is gone from
    /// <c>"Elsa"."WorkflowInstances"</c>) before sweeps may prune it (7 days: negligible storage,
    /// guaranteed longer than any possible late writer).
    /// </summary>
    public static readonly TimeSpan DefaultTombstoneRetention = TimeSpan.FromDays(7);

    private static readonly Regex SafeIdentifier = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    private readonly string _connectionString;
    private readonly string _schema;
    private readonly string _qualifiedTable;
    private readonly string _instancesTable;
    private readonly string _bookmarksTable;
    private readonly string _acquireExistingSql;
    private readonly string _acquireCreateSql;
    private readonly string _updateExistingClaimSql;
    private readonly string _lockSingleClaimSql;
    private readonly string _deleteBookmarkSql;
    private readonly string _pruneOrphanBookmarksSql;
    private readonly string _storeClaimInputSql;
    private readonly string _clearClaimSql;
    private readonly string _clearConsumedClaimSql;
    private readonly string _clearDeletedClaimsSql;
    private readonly string _checkSql;
    private readonly string _lockCheckSql;
    private readonly string _findPendingSql;
    private readonly string _snapshotRunningSql;
    private readonly string _snapshotByIdsSql;
    private readonly string _pruneSql;
    private readonly string _orderedSweepPageSql;
    private readonly string _orderedSweepMaxSql;
    private readonly string _orderedSweepCountSql;
    private readonly string _orderedSweepOffsetSql;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private readonly TaskCompletionSource _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool _allowLazyInit;
    private volatile bool _initialized;
    private volatile string? _failureReason;

    public PostgresRunClaimFence(string connectionString, string schema = DefaultSchema, bool allowLazyInit = false)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("Connection string is required.", nameof(connectionString));
        if (string.IsNullOrWhiteSpace(schema) || !SafeIdentifier.IsMatch(schema))
            throw new ArgumentException("Schema must be a valid SQL identifier.", nameof(schema));

        _connectionString = connectionString;
        _schema = schema;
        _allowLazyInit = allowLazyInit;
        _qualifiedTable = $"\"{schema}\".\"{TableName}\"";
        _instancesTable = $"\"{schema}\".\"WorkflowInstances\"";
        _bookmarksTable = $"\"{schema}\".\"Bookmarks\"";

        // Never create a claim row for an unknown instance id: only upsert when the instance
        // exists in Elsa's WorkflowInstances table or already has a tombstone row in claims.
        // Return directly from RETURNING (no separate CTE) so if a competing owner commits a
        // claimed_bookmark_id/claimed_input_json while we wait on the row lock, PostgreSQL's
        // EvalPlanQual returns the newly committed values instead of an older statement snapshot.
        _acquireExistingSql = $"""
            INSERT INTO {_qualifiedTable} (instance_id, generation, updated_at)
            SELECT @id, 1, NOW()
            WHERE EXISTS (SELECT 1 FROM {_instancesTable} WHERE "Id" = @id)
               OR EXISTS (SELECT 1 FROM {_qualifiedTable} WHERE instance_id = @id)
            ON CONFLICT (instance_id) DO UPDATE
            SET generation = {_qualifiedTable}.generation + 1,
                updated_at = NOW()
            RETURNING generation, claimed_bookmark_id, claimed_input_json;
            """;

        // Used only when creating a brand-new cell-generated instance id (CreateAndRunInstanceAsync).
        _acquireCreateSql = $"""
            INSERT INTO {_qualifiedTable} (instance_id, generation, updated_at)
            VALUES (@id, 1, NOW())
            ON CONFLICT (instance_id) DO UPDATE
            SET generation = {_qualifiedTable}.generation + 1,
                updated_at = NOW()
            RETURNING generation, claimed_bookmark_id, claimed_input_json;
            """;

        // Used after _lockSingleClaimSql has already locked the existing claim row FOR UPDATE.
        _updateExistingClaimSql = $"""
            UPDATE {_qualifiedTable}
            SET generation = generation + 1,
                updated_at = NOW()
            WHERE instance_id = @id
            RETURNING generation, claimed_bookmark_id, claimed_input_json;
            """;

        _lockSingleClaimSql = $"""
            SELECT generation, claimed_bookmark_id, claimed_input_json
            FROM {_qualifiedTable}
            WHERE instance_id = @id
            FOR UPDATE;
            """;

        _deleteBookmarkSql = $"""
            DELETE FROM {_bookmarksTable}
            WHERE "Id" = @bm AND "WorkflowInstanceId" = @id;
            """;

        _pruneOrphanBookmarksSql = $"""
            WITH locked AS (
                SELECT generation FROM {_qualifiedTable} WHERE instance_id = @id FOR UPDATE
            )
            DELETE FROM {_bookmarksTable}
            WHERE "WorkflowInstanceId" = @id
              AND NOT ("Id" = ANY(@liveIds))
              AND EXISTS (SELECT 1 FROM locked WHERE generation = @gen);
            """;

        _storeClaimInputSql = $"""
            UPDATE {_qualifiedTable}
            SET claimed_bookmark_id = @bm,
                claimed_input_json  = @input,
                updated_at          = NOW()
            WHERE instance_id = @id
              AND generation = @gen;
            """;

        _clearClaimSql = $"""
            UPDATE {_qualifiedTable}
            SET claimed_bookmark_id = NULL,
                claimed_input_json  = NULL,
                updated_at          = NOW()
            WHERE instance_id = @id
              AND generation = @gen;
            """;

        _clearConsumedClaimSql = $"""
            UPDATE {_qualifiedTable}
            SET claimed_bookmark_id = NULL,
                claimed_input_json  = NULL,
                updated_at          = NOW()
            WHERE instance_id = @id
              AND claimed_bookmark_id IS NOT NULL
              AND NOT (claimed_bookmark_id = ANY(@liveBms));
            """;

        _clearDeletedClaimsSql = $"""
            UPDATE {_qualifiedTable} c
            SET claimed_bookmark_id = NULL,
                claimed_input_json  = NULL,
                updated_at          = NOW()
            WHERE c.instance_id = ANY(@ids)
              AND c.claimed_bookmark_id IS NOT NULL
              AND NOT EXISTS (
                  SELECT 1 FROM {_instancesTable} w WHERE w."Id" = c.instance_id
              );
            """;

        _checkSql = $"""
            SELECT generation
            FROM {_qualifiedTable}
            WHERE instance_id = @id;
            """;

        _lockCheckSql = $"""
            SELECT instance_id, generation
            FROM {_qualifiedTable}
            WHERE instance_id = ANY(@ids)
            ORDER BY instance_id
            FOR UPDATE;
            """;

        _findPendingSql = $"""
            SELECT instance_id
            FROM {_qualifiedTable}
            WHERE instance_id = ANY(@ids)
              AND claimed_bookmark_id IS NOT NULL;
            """;

        // Batched snapshot queries executed inside ONE REPEATABLE READ READ ONLY transaction.
        _snapshotRunningSql = $"""
            SELECT w."Id", w."DefinitionId", w."DefinitionVersionId", w."Version",
                   w."ParentWorkflowInstanceId", w."CorrelationId", w."Name",
                   w."Status", w."SubStatus", w."CreatedAt", w."UpdatedAt", w."FinishedAt",
                   w."Data", w."DataCompressionAlgorithm",
                   (c.claimed_bookmark_id IS NOT NULL) AS has_pending_claim
            FROM {_instancesTable} w
            LEFT JOIN {_qualifiedTable} c ON c.instance_id = w."Id"
            WHERE (w."Status" = 'Running' OR (w."Status" = 'Finished' AND w."SubStatus" = 'Cancelled'))
              AND (@afterId IS NULL OR w."Id" > @afterId)
            ORDER BY w."Id"
            LIMIT @batchSize;
            """;

        _snapshotByIdsSql = $"""
            SELECT w."Id", w."DefinitionId", w."DefinitionVersionId", w."Version",
                   w."ParentWorkflowInstanceId", w."CorrelationId", w."Name",
                   w."Status", w."SubStatus", w."CreatedAt", w."UpdatedAt", w."FinishedAt",
                   w."Data", w."DataCompressionAlgorithm",
                   (c.claimed_bookmark_id IS NOT NULL) AS has_pending_claim
            FROM {_instancesTable} w
            LEFT JOIN {_qualifiedTable} c ON c.instance_id = w."Id"
            WHERE w."Id" = ANY(@ids);
            """;

        _pruneSql = $"""
            DELETE FROM {_qualifiedTable} c
            WHERE c.updated_at < @cutoff
              AND NOT EXISTS (
                  SELECT 1 FROM {_instancesTable} w WHERE w."Id" = c.instance_id
              );
            """;

        _orderedSweepPageSql = $"""
            SELECT "Id", "UpdatedAt"
            FROM {_instancesTable}
            WHERE "Status" = @status
              AND (@subStatus IS NULL OR "SubStatus" = @subStatus)
              AND (@beforeUpdated IS NULL OR "UpdatedAt" < @beforeUpdated)
              AND (@afterAt IS NULL OR ("UpdatedAt", "Id") > (@afterAt, @afterId))
              AND (@atMostAt IS NULL OR ("UpdatedAt", "Id") <= (@atMostAt, @atMostId))
            ORDER BY "UpdatedAt" ASC, "Id" ASC
            LIMIT @take;
            """;

        _orderedSweepMaxSql = $"""
            SELECT "Id", "UpdatedAt"
            FROM {_instancesTable}
            WHERE "Status" = @status
              AND (@subStatus IS NULL OR "SubStatus" = @subStatus)
              AND (@beforeUpdated IS NULL OR "UpdatedAt" < @beforeUpdated)
            ORDER BY "UpdatedAt" DESC, "Id" DESC
            LIMIT 1;
            """;

        _orderedSweepCountSql = $"""
            SELECT COUNT(*)
            FROM {_instancesTable}
            WHERE "Status" = @status
              AND (@subStatus IS NULL OR "SubStatus" = @subStatus)
              AND (@beforeUpdated IS NULL OR "UpdatedAt" < @beforeUpdated)
              AND (@atMostAt IS NULL OR ("UpdatedAt", "Id") <= (@atMostAt, @atMostId));
            """;

        _orderedSweepOffsetSql = $"""
            SELECT "Id", "UpdatedAt"
            FROM {_instancesTable}
            WHERE "Status" = @status
              AND (@subStatus IS NULL OR "SubStatus" = @subStatus)
              AND (@beforeUpdated IS NULL OR "UpdatedAt" < @beforeUpdated)
              AND (@atMostAt IS NULL OR ("UpdatedAt", "Id") <= (@atMostAt, @atMostId))
            ORDER BY "UpdatedAt" ASC, "Id" ASC
            LIMIT 1 OFFSET @offset;
            """;
    }

    public async Task<IReadOnlyList<(string Id, DateTimeOffset UpdatedAt)>?> ReadOrderedSweepPageAsync(
        WorkflowStatus status,
        WorkflowSubStatus? subStatus,
        DateTimeOffset? beforeUpdatedAt,
        (DateTimeOffset UpdatedAt, string Id)? afterCursor,
        (DateTimeOffset UpdatedAt, string Id)? atMostCursor,
        int take,
        CancellationToken ct)
    {
        if (!_initialized || take <= 0) return null;
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_orderedSweepPageSql, conn);
        cmd.Parameters.AddWithValue("status", status.ToString());
        cmd.Parameters.Add(new NpgsqlParameter<string?>("subStatus", subStatus?.ToString()) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset?>("beforeUpdated", beforeUpdatedAt) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz });
        cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset?>("afterAt", afterCursor?.UpdatedAt) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz });
        cmd.Parameters.Add(new NpgsqlParameter<string?>("afterId", afterCursor?.Id) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset?>("atMostAt", atMostCursor?.UpdatedAt) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz });
        cmd.Parameters.Add(new NpgsqlParameter<string?>("atMostId", atMostCursor?.Id) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        cmd.Parameters.AddWithValue("take", take);

        var page = new List<(string Id, DateTimeOffset UpdatedAt)>(Math.Min(take, 256));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            page.Add((reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1)));
        return page;
    }

    public async Task<(bool Supported, (DateTimeOffset UpdatedAt, string Id)? UpperBound, (DateTimeOffset UpdatedAt, string Id)? StartAfter)>
        ReadSweepRoundBoundsAsync(
            WorkflowStatus status,
            WorkflowSubStatus? subStatus,
            DateTimeOffset? beforeUpdatedAt,
            Func<int, int>? pickOffset,
            CancellationToken ct)
    {
        if (!_initialized) return (false, null, null);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        (DateTimeOffset UpdatedAt, string Id)? upperBound = null;
        await using (var maxCmd = new NpgsqlCommand(_orderedSweepMaxSql, conn))
        {
            maxCmd.Parameters.AddWithValue("status", status.ToString());
            maxCmd.Parameters.Add(new NpgsqlParameter<string?>("subStatus", subStatus?.ToString()) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
            maxCmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset?>("beforeUpdated", beforeUpdatedAt) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz });
            await using var maxReader = await maxCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await maxReader.ReadAsync(ct).ConfigureAwait(false))
                upperBound = (maxReader.GetFieldValue<DateTimeOffset>(1), maxReader.GetString(0));
        }

        if (upperBound is null || pickOffset is null)
            return (true, upperBound, null);

        long total;
        await using (var countCmd = new NpgsqlCommand(_orderedSweepCountSql, conn))
        {
            countCmd.Parameters.AddWithValue("status", status.ToString());
            countCmd.Parameters.Add(new NpgsqlParameter<string?>("subStatus", subStatus?.ToString()) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
            countCmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset?>("beforeUpdated", beforeUpdatedAt) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz });
            countCmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset?>("atMostAt", upperBound.Value.UpdatedAt) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz });
            countCmd.Parameters.Add(new NpgsqlParameter<string?>("atMostId", upperBound.Value.Id) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
            total = Convert.ToInt64(await countCmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
        }

        if (total <= 1) return (true, upperBound, null);
        var startIndex = pickOffset((int)Math.Min(total, int.MaxValue));
        if (startIndex <= 0) return (true, upperBound, null);

        await using var seekCmd = new NpgsqlCommand(_orderedSweepOffsetSql, conn);
        seekCmd.Parameters.AddWithValue("status", status.ToString());
        seekCmd.Parameters.Add(new NpgsqlParameter<string?>("subStatus", subStatus?.ToString()) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        seekCmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset?>("beforeUpdated", beforeUpdatedAt) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz });
        seekCmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset?>("atMostAt", upperBound.Value.UpdatedAt) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz });
        seekCmd.Parameters.Add(new NpgsqlParameter<string?>("atMostId", upperBound.Value.Id) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        seekCmd.Parameters.AddWithValue("offset", startIndex - 1);
        await using var reader = await seekCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? (true, upperBound, (reader.GetFieldValue<DateTimeOffset>(1), reader.GetString(0)))
            : (true, upperBound, null);
    }

    public string Schema => _schema;
    public bool IsReady => _initialized;
    public string? FailureReason => _failureReason;
    public Task WaitUntilReadyAsync(CancellationToken ct = default)
        => _initialized ? Task.CompletedTask : _readyTcs.Task.WaitAsync(ct);

    public async Task<IReadOnlySet<string>> FindPendingClaimIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
    {
        if (instanceIds.Count == 0)
            return ImmutableHashSet<string>.Empty;
        await EnsureReadyForRequestAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_findPendingSql, conn);
        cmd.Parameters.AddWithValue("ids", instanceIds.ToArray());
        HashSet<string>? pending = null;
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            pending ??= new HashSet<string>(StringComparer.Ordinal);
            pending.Add(reader.GetString(0));
        }
        return pending ?? (IReadOnlySet<string>)ImmutableHashSet<string>.Empty;
    }

    private const int SnapshotBatchSize = 200;

    public async Task<RunningInstanceSnapshot> ReadRunningSnapshotAsync(
        IWorkflowInstanceStore instances,
        IWorkflowStateSerializer? serializer,
        ICompressionCodecResolver? compressionResolver,
        CancellationToken ct)
    {
        if (!_initialized)
            throw new ListSnapshotUnavailableException("claim_fence_not_ready");
        if (serializer is null)
            throw new ListSnapshotUnavailableException("state_serializer_missing");

        try
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
            await using (var ro = new NpgsqlCommand("SET TRANSACTION READ ONLY;", conn, tx))
                await ro.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            var byId = new Dictionary<string, WorkflowInstance>(StringComparer.Ordinal);
            var pending = new HashSet<string>(StringComparer.Ordinal);
            var unreadable = new List<UnreadableRowInfo>();
            var unreadableIds = new HashSet<string>(StringComparer.Ordinal);

            string? afterId = null;
            while (true)
            {
                var (batchCount, lastId) = await ReadSnapshotBatchAsync(
                    conn, tx, _snapshotRunningSql, ids: null, afterId: afterId, batchSize: SnapshotBatchSize,
                    serializer, compressionResolver, byId, pending, unreadable, unreadableIds, skipCompletedCancelled: true, ct).ConfigureAwait(false);
                if (batchCount < SnapshotBatchSize || lastId is null)
                    break;
                afterId = lastId;
            }

            var missingChildren = IRunClaimFence.CollectMissingDirectiveChildIds(byId);
            for (var offset = 0; offset < missingChildren.Count; offset += SnapshotBatchSize)
            {
                var chunk = missingChildren.GetRange(offset, Math.Min(SnapshotBatchSize, missingChildren.Count - offset)).ToArray();
                await ReadSnapshotBatchAsync(
                    conn, tx, _snapshotByIdsSql, ids: chunk, afterId: null, batchSize: SnapshotBatchSize,
                    serializer, compressionResolver, byId, pending, unreadable, unreadableIds, skipCompletedCancelled: false, ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new RunningInstanceSnapshot(byId, pending, unreadable);
        }
        catch (ListSnapshotUnavailableException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            throw new ListSnapshotUnavailableException($"storage_error:{ex.GetType().Name}");
        }
    }

    public async Task<RunningInstanceSnapshot> ReadInstancesSnapshotByIdsAsync(
        IReadOnlyCollection<string> instanceIds,
        IWorkflowInstanceStore instances,
        IWorkflowStateSerializer? serializer,
        ICompressionCodecResolver? compressionResolver,
        CancellationToken ct)
    {
        if (!_initialized)
            throw new ListSnapshotUnavailableException("claim_fence_not_ready");
        if (serializer is null)
            throw new ListSnapshotUnavailableException("state_serializer_missing");
        if (instanceIds.Count == 0)
            return new RunningInstanceSnapshot(
                ImmutableDictionary<string, WorkflowInstance>.Empty,
                ImmutableHashSet<string>.Empty,
                Array.Empty<UnreadableRowInfo>());

        try
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
            await using (var ro = new NpgsqlCommand("SET TRANSACTION READ ONLY;", conn, tx))
                await ro.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            var byId = new Dictionary<string, WorkflowInstance>(instanceIds.Count, StringComparer.Ordinal);
            var pending = new HashSet<string>(StringComparer.Ordinal);
            var unreadable = new List<UnreadableRowInfo>();
            var unreadableIds = new HashSet<string>(StringComparer.Ordinal);

            var frontier = instanceIds.Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
            var visited = new HashSet<string>(frontier, StringComparer.Ordinal);
            while (frontier.Count > 0)
            {
                for (var offset = 0; offset < frontier.Count; offset += SnapshotBatchSize)
                {
                    var chunk = frontier.GetRange(offset, Math.Min(SnapshotBatchSize, frontier.Count - offset)).ToArray();
                    await ReadSnapshotBatchAsync(
                        conn, tx, _snapshotByIdsSql, ids: chunk, afterId: null, batchSize: SnapshotBatchSize,
                        serializer, compressionResolver, byId, pending, unreadable, unreadableIds, skipCompletedCancelled: false, ct).ConfigureAwait(false);
                }

                var next = new List<string>();
                foreach (var id in frontier)
                {
                    if (!byId.TryGetValue(id, out var inst)) continue;
                    foreach (var cid in IRunClaimFence.CollectChildDirectiveIds(inst))
                    {
                        if (visited.Add(cid))
                            next.Add(cid);
                    }
                }
                frontier = next;
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new RunningInstanceSnapshot(byId, pending, unreadable);
        }
        catch (ListSnapshotUnavailableException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            throw new ListSnapshotUnavailableException($"storage_error:{ex.GetType().Name}");
        }
    }

    private static async Task<(int Count, string? LastId)> ReadSnapshotBatchAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        string sql,
        string[]? ids,
        string? afterId,
        int batchSize,
        IWorkflowStateSerializer serializer,
        ICompressionCodecResolver? compressionResolver,
        Dictionary<string, WorkflowInstance> byId,
        HashSet<string> pending,
        List<UnreadableRowInfo> unreadable,
        HashSet<string> unreadableIds,
        bool skipCompletedCancelled,
        CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        if (ids is not null)
        {
            cmd.Parameters.AddWithValue("ids", ids);
        }
        else
        {
            cmd.Parameters.Add(new NpgsqlParameter<string?>("afterId", afterId) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
            cmd.Parameters.AddWithValue("batchSize", batchSize);
        }

        var count = 0;
        string? lastId = null;
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            count++;
            var rowId = reader.GetString(0);
            lastId = rowId;
            var defId = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            var defVerId = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
            var version = reader.IsDBNull(3) ? 0 : reader.GetInt32(3);
            var parentId = reader.IsDBNull(4) ? null : reader.GetString(4);
            var correlationId = reader.IsDBNull(5) ? null : reader.GetString(5);
            var name = reader.IsDBNull(6) ? null : reader.GetString(6);
            var statusRaw = reader.IsDBNull(7) ? null : reader.GetString(7);
            var subStatusRaw = reader.IsDBNull(8) ? null : reader.GetString(8);
            var createdAt = reader.GetFieldValue<DateTimeOffset>(9);
            var updatedAt = reader.GetFieldValue<DateTimeOffset>(10);
            var finishedAt = reader.IsDBNull(11) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(11);
            var data = reader.IsDBNull(12) ? null : reader.GetString(12);
            var compression = reader.IsDBNull(13) ? null : reader.GetString(13);
            var hasPending = !reader.IsDBNull(14) && reader.GetBoolean(14);

            var status = Enum.TryParse<WorkflowStatus>(statusRaw, ignoreCase: true, out var parsedStatus)
                ? parsedStatus : WorkflowStatus.Running;
            var subStatus = Enum.TryParse<WorkflowSubStatus>(subStatusRaw, ignoreCase: true, out var parsedSub)
                ? parsedSub : WorkflowSubStatus.Suspended;

            WorkflowState? state = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(data))
                {
                    var rawJson = data;
                    if (!string.IsNullOrWhiteSpace(compression)
                        && !string.Equals(compression, "None", StringComparison.OrdinalIgnoreCase))
                    {
                        if (compressionResolver is null)
                            throw new JsonException("missing_compression_codec_resolver");
                        var codec = compressionResolver.Resolve(compression);
                        rawJson = await codec.DecompressAsync(data, ct).ConfigureAwait(false);
                    }
                    state = serializer.Deserialize(rawJson);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                state = null;
            }

            if (state is null
                || state.Properties is null
                || (!string.IsNullOrEmpty(state.Id) && !string.Equals(state.Id, rowId, StringComparison.Ordinal)))
            {
                // Ownership is only trusted from metadata separate from the unreadable payload (e.g. a dedicated owner index).
                if (unreadableIds.Add(rowId))
                    unreadable.Add(new UnreadableRowInfo(rowId, ObservedTenantId: null));
                continue;
            }

            state.Id = rowId;
            state.Status = status;
            state.SubStatus = subStatus;

            if (skipCompletedCancelled && status == WorkflowStatus.Finished && !ElsaBrainCellBridgeService.IsHalfCancelled(state))
                continue;

            byId[rowId] = new WorkflowInstance
            {
                Id = rowId,
                DefinitionId = defId,
                DefinitionVersionId = defVerId,
                Version = version,
                ParentWorkflowInstanceId = parentId,
                CorrelationId = correlationId,
                Name = name,
                Status = status,
                SubStatus = subStatus,
                CreatedAt = createdAt,
                UpdatedAt = updatedAt,
                FinishedAt = finishedAt,
                WorkflowState = state,
            };

            if (hasPending)
                pending.Add(rowId);
        }

        return (count, lastId);
    }

    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        if (_initialized) return;
        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized) return;

            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);

            // Check first without running DDL so a role with no CREATE privilege succeeds when
            // the table is already present — and verify INSERT/UPDATE/DELETE in a rolled-back
            // transaction so a read-only table never counts as ready.
            if (await TableReadyAsync(conn, ct).ConfigureAwait(false))
            {
                await VerifyWriteAccessAsync(conn, ct).ConfigureAwait(false);
                _failureReason = null;
                _initialized = true;
                _readyTcs.TrySetResult();
                return;
            }

            // Serialize schema creation across all cells booting together against the same DB.
            var lockKey = PostgresAdvisoryDistributedLockProvider.ComputeAdvisoryKey($"{SchemaLockName}:{_schema}");
            await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_lock(@k)", conn))
            {
                lockCmd.Parameters.AddWithValue("k", lockKey);
                await lockCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            try
            {
                if (await TableReadyAsync(conn, ct).ConfigureAwait(false))
                {
                    await VerifyWriteAccessAsync(conn, ct).ConfigureAwait(false);
                    _failureReason = null;
                    _initialized = true;
                    _readyTcs.TrySetResult();
                    return;
                }

                var tableExists = await TableExistsAsync(conn, ct).ConfigureAwait(false);
                if (!tableExists)
                {
                    // Avoid running CREATE SCHEMA when the schema already exists (a role with CREATE
                    // on "Elsa" may not have CREATE on the database).
                    if (!await SchemaExistsAsync(conn, ct).ConfigureAwait(false))
                    {
                        await using var createSchema = new NpgsqlCommand($"CREATE SCHEMA \"{_schema}\";", conn);
                        await createSchema.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }

                    await using var createTable = new NpgsqlCommand($"""
                        CREATE TABLE {_qualifiedTable} (
                            instance_id TEXT PRIMARY KEY,
                            generation  BIGINT NOT NULL DEFAULT 1,
                            claimed_bookmark_id TEXT NULL,
                            claimed_input_json TEXT NULL,
                            updated_at  TIMESTAMPTZ NOT NULL DEFAULT NOW()
                        );
                        CREATE INDEX idx_{TableName}_updated_at
                            ON {_qualifiedTable} (updated_at);
                        """, conn);
                    await createTable.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    await using var alterTable = new NpgsqlCommand($"""
                        ALTER TABLE {_qualifiedTable} ADD COLUMN IF NOT EXISTS claimed_bookmark_id TEXT NULL;
                        ALTER TABLE {_qualifiedTable} ADD COLUMN IF NOT EXISTS claimed_input_json TEXT NULL;
                        """, conn);
                    await alterTable.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await VerifyWriteAccessAsync(conn, ct).ConfigureAwait(false);
                _failureReason = null;
                _initialized = true;
                _readyTcs.TrySetResult();
            }
            finally
            {
                try
                {
                    if (conn.State == ConnectionState.Open)
                    {
                        await using var unlockCmd = new NpgsqlCommand("SELECT pg_advisory_unlock(@k)", conn);
                        unlockCmd.Parameters.AddWithValue("k", lockKey);
                        await unlockCmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Closing the connection drops any remaining session advisory lock.
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _failureReason = "claim_fence_failed";
            throw;
        }
        finally
        {
            _initGate.Release();
        }
    }

    private async Task VerifyWriteAccessAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var cmd = new NpgsqlCommand($"""
                INSERT INTO {_qualifiedTable} (instance_id, generation, claimed_bookmark_id, claimed_input_json, updated_at)
                VALUES ('{ProbeInstanceId}', 1, NULL, NULL, NOW())
                ON CONFLICT (instance_id) DO UPDATE
                SET generation = {_qualifiedTable}.generation + 1,
                    claimed_bookmark_id = EXCLUDED.claimed_bookmark_id,
                    claimed_input_json = EXCLUDED.claimed_input_json,
                    updated_at = NOW();
                DELETE FROM {_qualifiedTable} WHERE instance_id = '{ProbeInstanceId}';
                """, conn, tx);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
        }
    }

    private async Task<bool> SchemaExistsAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM information_schema.schemata WHERE schema_name = @schema);", conn);
        cmd.Parameters.AddWithValue("schema", _schema);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }

    private async Task<bool> TableExistsAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = @schema AND table_name = @table);", conn);
        cmd.Parameters.AddWithValue("schema", _schema);
        cmd.Parameters.AddWithValue("table", TableName);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }

    private async Task<bool> TableReadyAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT COUNT(*) = 2
            FROM information_schema.columns
            WHERE table_schema = @schema
              AND table_name = @table
              AND column_name IN ('claimed_bookmark_id', 'claimed_input_json');
            """, conn);
        cmd.Parameters.AddWithValue("schema", _schema);
        cmd.Parameters.AddWithValue("table", TableName);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }

    private Task EnsureReadyForRequestAsync(CancellationToken ct)
    {
        if (_initialized) return Task.CompletedTask;
        if (_allowLazyInit) return EnsureSchemaAsync(ct);
        throw new InvalidOperationException("Run claim fence is not initialized; call EnsureSchemaAsync at startup.");
    }

    public async Task<RunClaimAcquisition?> AcquireAsync(string instanceId, bool createIfMissing, CancellationToken ct)
    {
        await EnsureReadyForRequestAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            // Lock any existing claim row FOR UPDATE BEFORE running the UPDATE / UPSERT so, when a claim
            // row exists, the BEFORE trigger's owner lock (FOR SHARE) is acquired AFTER the claim row lock
            // (matching the canonical lock order: claims -> instances -> bookmarks -> owners).
            bool exists;
            await using (var lockCmd = new NpgsqlCommand(_lockSingleClaimSql, conn, tx))
            {
                lockCmd.Parameters.AddWithValue("id", instanceId);
                await using var lockReader = await lockCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                exists = await lockReader.ReadAsync(ct).ConfigureAwait(false);
            }

            var sql = exists
                ? _updateExistingClaimSql
                : createIfMissing
                    ? _acquireCreateSql
                    : _acquireExistingSql;

            RunClaimAcquisition? result = null;
            await using (var cmd = new NpgsqlCommand(sql, conn, tx))
            {
                cmd.Parameters.AddWithValue("id", instanceId);
                await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var gen = reader.GetInt64(0);
                    var prevBm = reader.IsDBNull(1) ? null : reader.GetString(1);
                    var prevInput = reader.IsDBNull(2) ? null : reader.GetString(2);
                    result = new RunClaimAcquisition(gen, prevBm, prevInput);
                }
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return result;
        }
        catch
        {
            try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }
    }

    public async Task<BookmarkClaimResult> TryClaimBookmarkAsync(
        string instanceId,
        long generation,
        string bookmarkId,
        string inputJson,
        bool allowUnclaimedRecovery,
        Func<CancellationToken, Task<bool>>? deleteBookmarkFallback,
        CancellationToken ct)
    {
        await EnsureReadyForRequestAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            long currentGen;
            string? existingBm;
            string? existingInput;
            await using (var lockCmd = new NpgsqlCommand(_lockSingleClaimSql, conn, tx))
            {
                lockCmd.Parameters.AddWithValue("id", instanceId);
                await using var reader = await lockCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                    throw new RunClaimLostException(instanceId, generation);
                currentGen = reader.GetInt64(0);
                existingBm = reader.IsDBNull(1) ? null : reader.GetString(1);
                existingInput = reader.IsDBNull(2) ? null : reader.GetString(2);
            }
            if (currentGen != generation)
                throw new RunClaimLostException(instanceId, generation, currentGen);

            int deleted;
            await using (var delCmd = new NpgsqlCommand(_deleteBookmarkSql, conn, tx))
            {
                delCmd.Parameters.AddWithValue("bm", bookmarkId);
                delCmd.Parameters.AddWithValue("id", instanceId);
                deleted = await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (deleted > 0)
            {
                await using var updCmd = new NpgsqlCommand(_storeClaimInputSql, conn, tx);
                updCmd.Parameters.AddWithValue("id", instanceId);
                updCmd.Parameters.AddWithValue("gen", generation);
                updCmd.Parameters.AddWithValue("bm", bookmarkId);
                updCmd.Parameters.AddWithValue("input", inputJson);
                if (await updCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
                    throw new RunClaimLostException(instanceId, generation);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return new BookmarkClaimResult(BookmarkClaimOutcome.ClaimedFresh, inputJson);
            }

            if (string.Equals(existingBm, bookmarkId, StringComparison.Ordinal) && existingInput is not null)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return new BookmarkClaimResult(BookmarkClaimOutcome.ReplayedStoredClaim, existingInput);
            }

            if (allowUnclaimedRecovery)
            {
                await using var updCmd = new NpgsqlCommand(_storeClaimInputSql, conn, tx);
                updCmd.Parameters.AddWithValue("id", instanceId);
                updCmd.Parameters.AddWithValue("gen", generation);
                updCmd.Parameters.AddWithValue("bm", bookmarkId);
                updCmd.Parameters.AddWithValue("input", inputJson);
                if (await updCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
                    throw new RunClaimLostException(instanceId, generation);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return new BookmarkClaimResult(BookmarkClaimOutcome.ClaimedUnclaimedRecovery, inputJson);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new BookmarkClaimResult(BookmarkClaimOutcome.NotClaimed);
        }
        catch
        {
            try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }
    }

    internal async Task PruneOrphanBookmarksAsync(
        string instanceId, long generation, string[] liveBookmarkIds, CancellationToken ct)
    {
        await EnsureReadyForRequestAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_pruneOrphanBookmarksSql, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        cmd.Parameters.AddWithValue("gen", generation);
        cmd.Parameters.AddWithValue("liveIds", liveBookmarkIds);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task ClearBookmarkClaimAsync(string instanceId, long generation, CancellationToken ct)
    {
        await EnsureReadyForRequestAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            // Lock the existing claim row before UPDATE so triggers lock owners after claims.
            await using (var lockCmd = new NpgsqlCommand(_lockSingleClaimSql, conn, tx))
            {
                lockCmd.Parameters.AddWithValue("id", instanceId);
                await using var lockReader = await lockCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (!await lockReader.ReadAsync(ct).ConfigureAwait(false))
                {
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                    return;
                }
            }

            await using (var cmd = new NpgsqlCommand(_clearClaimSql, conn, tx))
            {
                cmd.Parameters.AddWithValue("id", instanceId);
                cmd.Parameters.AddWithValue("gen", generation);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }
    }

    public async Task<bool> IsCurrentAsync(string instanceId, long generation, CancellationToken ct)
    {
        await EnsureReadyForRequestAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_checkSql, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is not null and not DBNull && Convert.ToInt64(result) == generation;
    }

    public async Task<int> PruneExpiredTombstonesAsync(DateTimeOffset olderThan, CancellationToken ct)
    {
        await EnsureReadyForRequestAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_pruneSql, conn);
        cmd.Parameters.AddWithValue("cutoff", olderThan.UtcDateTime);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal static async Task VerifyInTransactionAsync(
        DbConnection connection, DbTransaction transaction, IReadOnlyList<RunClaimLease> leases, CancellationToken ct,
        IReadOnlyDictionary<string, string[]>? liveBookmarksByInstance = null)
    {
        if (leases.Count == 0) return;
        // Caller cancellation stays an OperationCanceledException; only a lost lock handle throws RunClaimLostException.
        ct.ThrowIfCancellationRequested();
        // Deduplicate by instance id keeping the newest (innermost) lease on the stack.
        var expected = new Dictionary<string, RunClaimLease>(StringComparer.Ordinal);
        foreach (var lease in leases)
        {
            if (lease.LostToken.IsCancellationRequested)
                throw new RunClaimLostException(lease.InstanceId, lease.Generation);
            expected.TryAdd(lease.InstanceId, lease);
        }

        if (connection is not NpgsqlConnection npgsqlConn || transaction is not NpgsqlTransaction npgsqlTx)
        {
            foreach (var lease in expected.Values)
            {
                if (!await lease.Fence.IsCurrentAsync(lease.InstanceId, lease.Generation, ct).ConfigureAwait(false))
                    throw new RunClaimLostException(lease.InstanceId, lease.Generation);
            }
            return;
        }

        var pgFence = expected.Values.Select(l => l.Fence).OfType<PostgresRunClaimFence>().FirstOrDefault();
        var lockCheckSql = pgFence?._lockCheckSql
            ?? $"""
                SELECT instance_id, generation
                FROM "{DefaultSchema}"."{TableName}"
                WHERE instance_id = ANY(@ids)
                ORDER BY instance_id
                FOR UPDATE;
                """;

        var ids = expected.Keys.OrderBy(id => id, StringComparer.Ordinal).ToArray();
        await using var cmd = new NpgsqlCommand(lockCheckSql, npgsqlConn, npgsqlTx);
        cmd.Parameters.AddWithValue("ids", ids);
        var actual = new Dictionary<string, long>(StringComparer.Ordinal);
        await using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                actual[reader.GetString(0)] = reader.GetInt64(1);
        }

        foreach (var (id, lease) in expected)
        {
            if (lease.LostToken.IsCancellationRequested)
                throw new RunClaimLostException(id, lease.Generation);
            if (!actual.TryGetValue(id, out var currentGen) || currentGen != lease.Generation)
                throw new RunClaimLostException(id, lease.Generation, actual.TryGetValue(id, out var g) ? g : null);
        }

        if (liveBookmarksByInstance is { Count: > 0 })
        {
            var clearSql = pgFence?._clearConsumedClaimSql
                ?? $"""
                    UPDATE "{DefaultSchema}"."{TableName}"
                    SET claimed_bookmark_id = NULL,
                        claimed_input_json  = NULL,
                        updated_at          = NOW()
                    WHERE instance_id = @id
                      AND claimed_bookmark_id IS NOT NULL
                      AND NOT (claimed_bookmark_id = ANY(@liveBms));
                    """;
            foreach (var (id, liveBms) in liveBookmarksByInstance)
            {
                if (!expected.ContainsKey(id)) continue;
                await using var clearCmd = new NpgsqlCommand(clearSql, npgsqlConn, npgsqlTx);
                clearCmd.Parameters.AddWithValue("id", id);
                clearCmd.Parameters.AddWithValue("liveBms", liveBms);
                await clearCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    internal static async Task ClearClaimsForDeletedInstancesAsync(
        DbConnection connection, DbTransaction transaction, IReadOnlyList<RunClaimLease> leases, CancellationToken ct)
    {
        if (leases.Count == 0 || connection is not NpgsqlConnection npgsqlConn || transaction is not NpgsqlTransaction npgsqlTx)
            return;
        var ids = leases.Select(l => l.InstanceId).Distinct(StringComparer.Ordinal).ToArray();
        var pgFence = leases.Select(l => l.Fence).OfType<PostgresRunClaimFence>().FirstOrDefault();
        var sql = pgFence?._clearDeletedClaimsSql
            ?? $"""
                UPDATE "{DefaultSchema}"."{TableName}" c
                SET claimed_bookmark_id = NULL,
                    claimed_input_json  = NULL,
                    updated_at          = NOW()
                WHERE c.instance_id = ANY(@ids)
                  AND c.claimed_bookmark_id IS NOT NULL
                  AND NOT EXISTS (
                      SELECT 1 FROM "{DefaultSchema}"."WorkflowInstances" w WHERE w."Id" = c.instance_id
                  );
                """;
        await using var cmd = new NpgsqlCommand(sql, npgsqlConn, npgsqlTx);
        cmd.Parameters.AddWithValue("ids", ids);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal static void VerifyInTransactionSync(
        DbConnection connection, DbTransaction transaction, IReadOnlyList<RunClaimLease> leases,
        IReadOnlyDictionary<string, string[]>? liveBookmarksByInstance = null)
        => VerifyInTransactionAsync(connection, transaction, leases, CancellationToken.None, liveBookmarksByInstance).GetAwaiter().GetResult();
}

/// <summary>Canonical JSON codec for accepted bookmark claim inputs.</summary>
internal static class ClaimInputCodec
{
    public static string Serialize(IDictionary<string, object> input)
    {
        var canonical = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in input)
            canonical[key] = value?.ToString() ?? string.Empty;
        return JsonSerializer.Serialize(canonical);
    }

    public static IDictionary<string, object> Deserialize(string json)
    {
        var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new();
        var dict = new Dictionary<string, object>(raw.Count, StringComparer.Ordinal);
        foreach (var (key, value) in raw)
            dict[key] = value;
        return dict;
    }

    /// <summary>
    /// Compares a stored claim input against a new incoming request's input, ignoring acceptance
    /// timestamps (<see cref="DesktopStepMailbox.InputHumanAcceptedAtMs"/> and
    /// <see cref="DesktopStepMailbox.InputReceiptAcceptedAtMs"/>) so retrying the same
    /// answer or receipt after a kill matches while any differing choice/receipt/actor does not.
    /// </summary>
    public static bool InputsMatch(string storedJson, IDictionary<string, object> incoming)
    {
        var stored = JsonSerializer.Deserialize<Dictionary<string, string>>(storedJson) ?? new();
        stored.Remove(DesktopStepMailbox.InputHumanAcceptedAtMs);
        stored.Remove(DesktopStepMailbox.InputReceiptAcceptedAtMs);
        stored.Remove(DesktopStepMailbox.InputRequestFingerprint);
        var normalized = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in incoming)
        {
            if (string.Equals(key, DesktopStepMailbox.InputHumanAcceptedAtMs, StringComparison.Ordinal)
                || string.Equals(key, DesktopStepMailbox.InputReceiptAcceptedAtMs, StringComparison.Ordinal)
                || string.Equals(key, DesktopStepMailbox.InputRequestFingerprint, StringComparison.Ordinal))
                continue;
            normalized[key] = value?.ToString() ?? string.Empty;
        }
        if (stored.Count != normalized.Count) return false;
        foreach (var (key, value) in stored)
            if (!normalized.TryGetValue(key, out var other) || !string.Equals(value, other, StringComparison.Ordinal))
                return false;
        return true;
    }
}

/// <summary>Result of finishing an accepted stored claim input before proceeding.</summary>
internal sealed record FinishedStoredClaim(WorkflowState State, string BookmarkId, string StoredInputJson);

/// <summary>
/// Thrown under an instance lock when a stored claim or child cancel cannot proceed locally
/// because this instance or an ancestor has a pending cancel (carrying <see cref="HighestMarkedId"/>)
/// or ancestry could not be verified (<see cref="HighestMarkedId"/> is <c>null</c>).
/// Callers catch this outside the child lock so parent-before-child lock order is preserved.
/// </summary>
internal sealed class StoredClaimBlockedByCancelException(string? highestMarkedId)
    : Exception(highestMarkedId is not null
        ? $"Stored claim blocked by pending cancel on '{highestMarkedId}'."
        : "Stored claim blocked by unresolved ancestry.")
{
    public string? HighestMarkedId { get; } = highestMarkedId;
}

/// <summary>
/// Single guarded entry point called under the run's lock at the start of every path that advances a run
/// (<c>next-step</c>, <c>respond</c>, <c>continue</c>, start replay, expiry, and the timer):
/// checks ancestry first so a stored claim never executes under a marked/half-cancelled or unresolved
/// ancestor, then finishes any previously accepted input stored with a claim.
/// </summary>
internal static class StoredClaimFinisher
{
    public static bool HasPending(string instanceId)
        => WorkflowRunClaimContext.CurrentLeaseFor(instanceId)
            is { PreviousClaimedBookmarkId.Length: > 0, PreviousClaimedInputJson.Length: > 0 };

    public static async Task<(WorkflowState State, FinishedStoredClaim? Finished)> FinishIfPendingAsync(
        IWorkflowClient client, WorkflowState state, IBookmarkStore? bookmarks, IWorkflowInstanceStore? instances, CancellationToken ct)
    {
        var lease = WorkflowRunClaimContext.CurrentLeaseFor(state.Id);
        if (lease is not { PreviousClaimedBookmarkId: { Length: > 0 } claimedBm, PreviousClaimedInputJson: { Length: > 0 } storedJson })
            return (state, null);

        if (state.Status == WorkflowStatus.Finished
            || !state.Bookmarks.Any(b => string.Equals(b.Id, claimedBm, StringComparison.Ordinal)))
        {
            if (lease.Fence is InMemoryRunClaimFence)
                await lease.Fence.ClearBookmarkClaimAsync(state.Id, lease.Generation, CancellationToken.None).ConfigureAwait(false);
            return (state, null);
        }

        var ancestry = await ElsaBrainCellBridgeService.InspectAncestryAsync(instances, state, ct).ConfigureAwait(false);
        if (ancestry.Outcome != ElsaBrainCellBridgeService.AncestryOutcome.Clear)
            throw new StoredClaimBlockedByCancelException(
                ancestry.Outcome == ElsaBrainCellBridgeService.AncestryOutcome.CancelRequested ? ancestry.HighestMarkedId : null);

        // Prune orphan bookmark rows left behind by an earlier crash before replaying the stored input.
        var liveIds = state.Bookmarks.Select(b => b.Id).ToArray();
        if (bookmarks is not null)
        {
            var liveSet = liveIds.ToHashSet(StringComparer.Ordinal);
            var orphanIds = (await bookmarks.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = state.Id }, ct).ConfigureAwait(false))
                .Where(b => !liveSet.Contains(b.Id))
                .Select(b => b.Id)
                .ToList();
            if (orphanIds.Count > 0)
                await bookmarks.DeleteAsync(new BookmarkFilter { BookmarkIds = orphanIds }, ct).ConfigureAwait(false);
        }
        else if (lease.Fence is PostgresRunClaimFence pgFence)
        {
            await pgFence.PruneOrphanBookmarksAsync(state.Id, lease.Generation, liveIds, ct).ConfigureAwait(false);
        }

        await client.RunInstanceAsync(new RunWorkflowInstanceRequest
        {
            BookmarkId = claimedBm,
            Input = ClaimInputCodec.Deserialize(storedJson),
        }, ct).ConfigureAwait(false);

        var updated = await client.ExportStateAsync(ct).ConfigureAwait(false);
        if (lease.Fence is InMemoryRunClaimFence
            && (updated.Status == WorkflowStatus.Finished
                || !updated.Bookmarks.Any(b => string.Equals(b.Id, claimedBm, StringComparison.Ordinal))))
        {
            await lease.Fence.ClearBookmarkClaimAsync(state.Id, lease.Generation, CancellationToken.None).ConfigureAwait(false);
        }

        return (updated, new FinishedStoredClaim(updated, claimedBm, storedJson));
    }
}

/// <summary>
/// EF Core <see cref="SaveChangesInterceptor"/> attached to Elsa's management and runtime
/// DbContexts: wraps every fenced <c>SaveChanges</c> in a PostgreSQL transaction, locks
/// <c>"Elsa"."tamma_brain_run_claims" ... FOR UPDATE</c> inside that same transaction, and
/// atomically clears stored claim input ONLY once the saved <see cref="WorkflowInstance"/>
/// no longer contains the claimed bookmark (or is finished/deleted).
/// </summary>
public sealed class RunClaimFencingSaveChangesInterceptor : SaveChangesInterceptor
{
    private readonly ConditionalWeakTable<DbContext, IDbContextTransaction> _ownedTransactions = new();

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (result.HasResult || eventData.Context is not { } db) return result;
        if (_ownedTransactions.TryGetValue(db, out _)) return result;
        var leases = WorkflowRunClaimContext.CurrentLeases;
        if (leases.Count == 0 || !db.ChangeTracker.HasChanges()) return result;

        Dictionary<string, string[]>? liveBookmarksByInstance = null;
        foreach (var entry in db.ChangeTracker.Entries<WorkflowInstance>())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
                continue;
            if (entry.State == EntityState.Deleted || entry.Entity.Status == WorkflowStatus.Finished)
            {
                liveBookmarksByInstance ??= new Dictionary<string, string[]>(StringComparer.Ordinal);
                liveBookmarksByInstance[entry.Entity.Id] = Array.Empty<string>();
            }
            else if (entry.Entity.WorkflowState?.Bookmarks is { } bookmarks)
            {
                liveBookmarksByInstance ??= new Dictionary<string, string[]>(StringComparer.Ordinal);
                liveBookmarksByInstance[entry.Entity.Id] = bookmarks.Select(b => b.Id).ToArray();
            }
            // When WorkflowState is null (live bookmarks unknown), omit the instance from
            // liveBookmarksByInstance so VerifyInTransactionAsync still enforces the generation
            // lock without clearing any unfinished stored claim input.
        }

        IDbContextTransaction? owned = null;
        if (db.Database.CurrentTransaction is null)
        {
            owned = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            _ownedTransactions.AddOrUpdate(db, owned);
        }

        try
        {
            var tx = (db.Database.CurrentTransaction ?? owned)!.GetDbTransaction();
            await PostgresRunClaimFence.VerifyInTransactionAsync(tx.Connection!, tx, leases, cancellationToken, liveBookmarksByInstance)
                .ConfigureAwait(false);
        }
        catch
        {
            if (owned is not null && _ownedTransactions.Remove(db))
            {
                try { await owned.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                await owned.DisposeAsync().ConfigureAwait(false);
            }
            throw;
        }

        return result;
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        => SavingChangesAsync(eventData, result, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } db && _ownedTransactions.TryGetValue(db, out var owned) && _ownedTransactions.Remove(db))
        {
            try
            {
                await owned.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await owned.DisposeAsync().ConfigureAwait(false);
            }
        }
        return result;
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
        => SavedChangesAsync(eventData, result, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    private async Task RollbackOwnedTransactionAsync(DbContext? db)
    {
        if (db is not null && _ownedTransactions.TryGetValue(db, out var owned) && _ownedTransactions.Remove(db))
        {
            try { await owned.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            await owned.DisposeAsync().ConfigureAwait(false);
        }
    }

    public override Task SaveChangesFailedAsync(
        DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
        => RollbackOwnedTransactionAsync(eventData.Context);

    public override void SaveChangesFailed(DbContextErrorEventData eventData)
        => SaveChangesFailedAsync(eventData, CancellationToken.None).GetAwaiter().GetResult();

    public override Task SaveChangesCanceledAsync(
        DbContextEventData eventData, CancellationToken cancellationToken = default)
        => RollbackOwnedTransactionAsync(eventData.Context);

    public override void SaveChangesCanceled(DbContextEventData eventData)
        => SaveChangesCanceledAsync(eventData, CancellationToken.None).GetAwaiter().GetResult();
}

/// <summary>
/// EF Core <see cref="DbCommandInterceptor"/> covering direct SQL mutations that bypass
/// <c>SaveChanges</c> (specifically <c>ExecuteDeleteAsync</c> on <c>"Elsa"."Bookmarks"</c>,
/// <c>"Elsa"."WorkflowInstances"</c>, and execution log tables, as well as
/// <c>ExecuteUpdateAsync</c>): checks <c>"Elsa"."tamma_brain_run_claims" ... FOR UPDATE</c>
/// inside the same PostgreSQL transaction.
/// </summary>
public sealed class RunClaimFencingCommandInterceptor : DbCommandInterceptor
{
    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        // Elsa registers multiple persistence features on the same DbContext (e.g. definitions and
        // instances share ManagementElsaDbContext), which can attach this interceptor more than once.
        // Never re-execute an already-suppressed command or its second run overwrites rows-affected with 0.
        if (result.HasResult) return result;
        var leases = WorkflowRunClaimContext.CurrentLeases;
        if (leases.Count == 0 || !IsFencedMutation(command.CommandText)) return result;

        var conn = command.Connection!;
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        var isInstanceDelete = IsWorkflowInstanceDelete(command.CommandText);

        if (command.Transaction is not null)
        {
            await PostgresRunClaimFence.VerifyInTransactionAsync(conn, command.Transaction, leases, cancellationToken)
                .ConfigureAwait(false);
            if (!isInstanceDelete)
                return result;

            var existingTxRows = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (existingTxRows > 0)
                await PostgresRunClaimFence.ClearClaimsForDeletedInstancesAsync(conn, command.Transaction, leases, cancellationToken)
                    .ConfigureAwait(false);
            return InterceptionResult<int>.SuppressWithResult(existingTxRows);
        }

        await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await PostgresRunClaimFence.VerifyInTransactionAsync(conn, tx, leases, cancellationToken)
                .ConfigureAwait(false);
            command.Transaction = tx;
            var rows = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (isInstanceDelete && rows > 0)
                await PostgresRunClaimFence.ClearClaimsForDeletedInstancesAsync(conn, tx, leases, cancellationToken)
                    .ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return InterceptionResult<int>.SuppressWithResult(rows);
        }
        catch
        {
            try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }
        finally
        {
            command.Transaction = null;
        }
    }

    private static bool IsWorkflowInstanceDelete(string? sql)
        => !string.IsNullOrWhiteSpace(sql)
           && sql.AsSpan().TrimStart().StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)
           && sql.Contains("WorkflowInstances", StringComparison.OrdinalIgnoreCase);

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        => NonQueryExecutingAsync(command, eventData, result, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    private static bool IsFencedMutation(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) return false;
        var span = sql.AsSpan().TrimStart();
        if (!(span.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)
              || span.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
              || span.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)))
            return false;
        return !sql.Contains(PostgresRunClaimFence.TableName, StringComparison.OrdinalIgnoreCase);
    }
}
