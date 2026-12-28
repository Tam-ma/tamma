using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elsa.Common;
using Elsa.Scheduling.Bookmarks;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.State;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;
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
public sealed record RunClaimAcquisition(
    long Generation,
    string? PreviousClaimedBookmarkId,
    string? PreviousClaimedInputJson = null,
    DateTimeOffset? DatabaseUtcNow = null);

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
    string? StoredInputJson = null,
    DateTimeOffset? DatabaseUtcNow = null);

/// <summary>One active durable claim held by the current async execution flow.</summary>
public sealed record RunClaimLease(
    string InstanceId,
    long Generation,
    CancellationToken LostToken,
    IRunClaimFence Fence,
    string? PreviousClaimedBookmarkId = null,
    string? PreviousClaimedInputJson = null,
    DateTimeOffset? DatabaseUtcNow = null);

/// <summary>Snapshot of unsettled pending receipts and overdue deadlines for metrics.</summary>
public sealed record ClaimBacklogSnapshot(
    long UnsettledReceipts,
    DateTimeOffset? OldestReceiptAt,
    long OverdueDeadlines,
    DateTimeOffset? OldestDeadlineAt,
    DateTimeOffset? AsOf = null);

/// <summary>One item claimed for reconciliation together with the database lease deadline.</summary>
public sealed record ClaimedSweepItem(string InstanceId, DateTimeOffset LeaseUntil, bool Rejected = false);

/// <summary>Shared predicate for whether a claim row carries pending receipt/input data.</summary>
internal static class RunClaimPendingPredicate
{
    internal const string SqlPredicate = "(claimed_bookmark_id IS NOT NULL OR claimed_input_json IS NOT NULL)";
    internal const string AliasedSqlPredicate = "(c.claimed_bookmark_id IS NOT NULL OR c.claimed_input_json IS NOT NULL)";

    public static bool IsPending(string? claimedBookmarkId, string? claimedInputJson)
        => !string.IsNullOrEmpty(claimedBookmarkId) || !string.IsNullOrEmpty(claimedInputJson);
}

/// <summary>
/// Extracts <c>Elsa.Delay</c> deadline timestamps directly from a Brain run's <see cref="WorkflowState"/>.
/// </summary>
internal static class WorkflowDelayDeadline
{
    public const string DelayBookmarkName = "Elsa.Delay";

    public static DateTimeOffset? ExtractDelayResumeAt(WorkflowState state, Bookmark bm)
    {
        if (bm.Payload is DelayPayload dp)
            return dp.ResumeAt;
        if (bm.Payload is JsonElement el && el.ValueKind == JsonValueKind.Object)
        {
            if ((el.TryGetProperty("ResumeAt", out var r) || el.TryGetProperty("resumeAt", out r))
                && r.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(r.GetString(), out var parsed))
                return parsed;
        }

        if (state.Properties.TryGetValue(DesktopStepMailbox.DirectiveProperty, out var raw))
        {
            try
            {
                var directive = DesktopStepMailbox.Read(raw);
                if (directive is not null && string.Equals(directive.BookmarkId, bm.Id, StringComparison.Ordinal))
                {
                    if (directive.ExpiresAtMs is > 0)
                        return DateTimeOffset.FromUnixTimeMilliseconds(directive.ExpiresAtMs.Value);
                    if (directive.RetryAtMs is > 0)
                        return DateTimeOffset.FromUnixTimeMilliseconds(directive.RetryAtMs.Value);
                }
            }
            catch (JsonException) { }
        }
        return null;
    }

    /// <summary>
    /// Earliest open <c>Elsa.Delay</c> deadline in <paramref name="state"/> for a running Brain run,
    /// or <c>null</c> if finished, non-Brain, or no open deadline exists.
    /// </summary>
    public static DateTimeOffset? EarliestDueAt(WorkflowState? state)
    {
        if (state is null || state.Status != WorkflowStatus.Running)
            return null;
        if (!SeatErasureKeys.IsBrainInstanceId(state.Id))
            return null;

        DateTimeOffset? earliest = null;
        foreach (var bm in state.Bookmarks)
        {
            if (!string.Equals(bm.Name, DelayBookmarkName, StringComparison.Ordinal))
                continue;
            if (ExtractDelayResumeAt(state, bm) is not { } at)
                continue;
            if (earliest is null || at < earliest.Value)
                earliest = at;
        }
        return earliest;
    }

    /// <summary>All open <c>Elsa.Delay</c> bookmarks in <paramref name="state"/> ordered earliest first.</summary>
    public static List<(Bookmark Bookmark, DateTimeOffset ResumeAt)> OrderedDelayBookmarks(WorkflowState state)
    {
        var list = new List<(Bookmark Bookmark, DateTimeOffset ResumeAt)>();
        foreach (var bm in state.Bookmarks)
        {
            if (!string.Equals(bm.Name, DelayBookmarkName, StringComparison.Ordinal))
                continue;
            if (ExtractDelayResumeAt(state, bm) is { } at)
                list.Add((bm, at));
        }
        list.Sort((a, b) => a.ResumeAt.CompareTo(b.ResumeAt));
        return list;
    }
}

/// <summary>
/// Durable monotonic per-instance claim fence and indexed deadline/receipt queue.
/// Every lock acquisition for <c>workflow-instance:{id}</c> increments an existing instance's
/// generation (without creating rows for unknown ids or touching <c>accepted_at</c>); bookmark
/// claim deletes the bookmark row and records receipt acceptance with receipt data and
/// <c>accepted_at</c> in one transaction; every state save updates <c>due_at</c> and clears
/// consumed pending receipt data in the same database transaction.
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
        CancellationToken ct,
        string? acceptedAtInputKey = null);
    Task ClearBookmarkClaimAsync(string instanceId, long generation, CancellationToken ct);
    /// <summary>
    /// Clears pending receipt and deadline columns for a claim whose workflow instance is confirmed
    /// missing, without renewing <c>updated_at</c>, so the row stops re-entering sweeps and ages
    /// out into tombstone pruning.
    /// </summary>
    Task ClearMissingInstanceClaimAsync(string instanceId, long generation, CancellationToken ct);
    Task<bool> IsCurrentAsync(string instanceId, long generation, CancellationToken ct);
    Task<bool> HasStoredInputAsync(string instanceId, CancellationToken ct);
    Task<int> PruneExpiredTombstonesAsync(DateTimeOffset olderThan, CancellationToken ct);

    /// <summary>Returns the authoritative current UTC timestamp from the claim store's clock.</summary>
    Task<DateTimeOffset> GetCurrentTimeAsync(CancellationToken ct);

    /// <summary>
    /// Deletes a single bookmark row directly by (<paramref name="instanceId"/>, <paramref name="bookmarkId"/>)
    /// without deserializing its metadata, fenced by <paramref name="generation"/>.
    /// </summary>
    Task<int> DeleteBookmarkRowDirectAsync(string instanceId, string bookmarkId, long generation, CancellationToken ct);

    /// <summary>
    /// Claims up to <paramref name="limit"/> instance ids with pending receipts whose
    /// <c>accepted_at</c> is older than <paramref name="grace"/> and <c>next_try_at</c>
    /// has passed according to the store's clock, ordered oldest first, moving <c>next_try_at</c>
    /// by <paramref name="leaseDuration"/> under <c>FOR UPDATE SKIP LOCKED</c>.
    /// </summary>
    Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueReceiptsAsync(
        TimeSpan grace,
        TimeSpan leaseDuration,
        int limit,
        IReadOnlyCollection<string>? excludeIds,
        CancellationToken ct);

    /// <summary>
    /// Claims up to <paramref name="limit"/> instance ids with <c>due_at</c> older than
    /// <paramref name="grace"/> and <c>next_try_at</c> passed according to the store's clock,
    /// ordered oldest first, moving <c>next_try_at</c> by <paramref name="leaseDuration"/>
    /// under <c>FOR UPDATE SKIP LOCKED</c>.
    /// </summary>
    Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueDeadlinesAsync(
        TimeSpan grace,
        TimeSpan leaseDuration,
        int limit,
        IReadOnlyCollection<string>? excludeIds,
        CancellationToken ct);

    /// <summary>
    /// Increments <c>tries</c> and sets <c>next_try_at</c> using the store's clock with exponential
    /// backoff capped at <paramref name="maxDelay"/>, only while <c>next_try_at</c> still matches
    /// <paramref name="expectedLeaseUntil"/>.
    /// </summary>
    Task RecordSweepBackoffAsync(
        string instanceId,
        DateTimeOffset expectedLeaseUntil,
        TimeSpan baseDelay,
        TimeSpan maxDelay,
        CancellationToken ct);

    /// <summary>
    /// Releases a sweep lease (<c>next_try_at = NULL</c> only when still equal to
    /// <paramref name="leaseUntil"/>) when an ineligible cell skips a run so an able peer can pick it up immediately.
    /// </summary>
    Task ReleaseSweepLeaseAsync(string instanceId, DateTimeOffset leaseUntil, CancellationToken ct);

    /// <summary>Updates <c>due_at</c> for the current lease owner (used for in-memory stores and stale-column self-healing).</summary>
    Task SyncDueAtAsync(string instanceId, long generation, DateTimeOffset? dueAt, CancellationToken ct);

    /// <summary>Repeatable startup backfill: fills <c>due_at</c> without bumping generation or overwriting a newer value.</summary>
    Task BackfillDueAtAsync(string instanceId, DateTimeOffset dueAt, CancellationToken ct);

    /// <summary>Repeatable startup backfill: fills <c>accepted_at</c> from <c>updated_at</c> for pre-upgrade pending claims.</summary>
    Task BackfillAcceptedAtAsync(CancellationToken ct);

    /// <summary>Lightweight snapshot of pending receipts and overdue deadlines evaluated on the store's clock.</summary>
    Task<ClaimBacklogSnapshot> GetBacklogSnapshotAsync(CancellationToken ct);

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

    public static IDisposable Push(RunClaimLease lease)
    {
        var previous = Leases.Value;
        var previousEventFence = EventPersistenceMiddleware.FlushFence.Value;
        var next = (previous ?? ImmutableStack<RunClaimLease>.Empty).Push(lease);
        Leases.Value = next;
        EventPersistenceMiddleware.FlushFence.Value = VerifyCurrentAsync;
        var clockScope = lease.DatabaseUtcNow is { } dbNow ? BrainCellRunClock.Push(dbNow) : null;
        return new Scope(previous, previousEventFence, clockScope);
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
        Func<CancellationToken, Task<bool>>? previousEventFence,
        IDisposable? clockScope) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            clockScope?.Dispose();
            Leases.Value = previous;
            EventPersistenceMiddleware.FlushFence.Value = previousEventFence;
        }
    }
}

/// <summary>In-memory claim fence for single-process unit tests without PostgreSQL.</summary>
public sealed class InMemoryRunClaimFence : IRunClaimFence
{
    private sealed record Entry(
        long Generation,
        string? ClaimedBookmarkId,
        string? ClaimedInputJson,
        DateTimeOffset UpdatedAt,
        DateTimeOffset? DueAt = null,
        DateTimeOffset? AcceptedAt = null,
        DateTimeOffset? NextTryAt = null,
        int Tries = 0);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly object _batchLock = new();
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
    public bool HasStoredInput(string instanceId) => _entries.TryGetValue(instanceId, out var e)
        && RunClaimPendingPredicate.IsPending(e.ClaimedBookmarkId, e.ClaimedInputJson);
    public long GenerationOf(string instanceId) => _entries.TryGetValue(instanceId, out var e) ? e.Generation : 0;
    public DateTimeOffset? UpdatedAtOf(string instanceId) => _entries.TryGetValue(instanceId, out var e) ? e.UpdatedAt : null;
    public DateTimeOffset? DueAtOf(string instanceId) => _entries.TryGetValue(instanceId, out var e) ? e.DueAt : null;
    public DateTimeOffset? AcceptedAtOf(string instanceId) => _entries.TryGetValue(instanceId, out var e) ? e.AcceptedAt : null;
    public DateTimeOffset? NextTryAtOf(string instanceId) => _entries.TryGetValue(instanceId, out var e) ? e.NextTryAt : null;
    public int TriesOf(string instanceId) => _entries.TryGetValue(instanceId, out var e) ? e.Tries : 0;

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
            if (_entries.TryGetValue(id, out var e) && RunClaimPendingPredicate.IsPending(e.ClaimedBookmarkId, e.ClaimedInputJson))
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
            if (_entries.TryGetValue(id, out var e) && RunClaimPendingPredicate.IsPending(e.ClaimedBookmarkId, e.ClaimedInputJson))
            {
                pending ??= new HashSet<string>(StringComparer.Ordinal);
                pending.Add(id);
            }
        }
        return pending ?? (IReadOnlySet<string>)ImmutableHashSet<string>.Empty;
    }

    internal void SetRawPendingForTesting(string instanceId, string? bookmarkId, string? inputJson, DateTimeOffset? acceptedAt = null)
    {
        var now = _time.GetUtcNow();
        _entries.AddOrUpdate(
            instanceId,
            _ => new Entry(1, bookmarkId, inputJson, now, AcceptedAt: acceptedAt),
            (_, cur) => cur with { ClaimedBookmarkId = bookmarkId, ClaimedInputJson = inputJson, AcceptedAt = acceptedAt ?? cur.AcceptedAt });
        Interlocked.Increment(ref _mutationVersion);
    }

    public async Task<RunClaimAcquisition?> AcquireAsync(string instanceId, bool createIfMissing, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var instanceExists = _instanceExists is null || await _instanceExists(instanceId, ct).ConfigureAwait(false);
        if (!createIfMissing && !_entries.ContainsKey(instanceId) && !instanceExists)
            return null;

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
                // Acquire never changes accepted_at, and never renews updated_at when the instance is already missing.
                return current with
                {
                    Generation = current.Generation + 1,
                    UpdatedAt = instanceExists || createIfMissing ? now : current.UpdatedAt,
                };
            });
        return new RunClaimAcquisition(updated.Generation, prevBookmark, prevInput, now);
    }

    public async Task<BookmarkClaimResult> TryClaimBookmarkAsync(
        string instanceId,
        long generation,
        string bookmarkId,
        string inputJson,
        bool allowUnclaimedRecovery,
        Func<CancellationToken, Task<bool>>? deleteBookmarkFallback,
        CancellationToken ct,
        string? acceptedAtInputKey = null)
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
                var acceptedAt = current.AcceptedAt ?? now;
                var stampedInput = string.IsNullOrEmpty(acceptedAtInputKey)
                    ? inputJson
                    : ClaimInputCodec.WithAcceptedAt(inputJson, acceptedAtInputKey, acceptedAt);
                var next = current with
                {
                    ClaimedBookmarkId = bookmarkId,
                    ClaimedInputJson = stampedInput,
                    AcceptedAt = acceptedAt,
                    NextTryAt = null,
                    Tries = 0,
                    UpdatedAt = now,
                };
                if (_entries.TryUpdate(instanceId, next, current))
                {
                    Interlocked.Increment(ref _mutationVersion);
                    return new BookmarkClaimResult(BookmarkClaimOutcome.ClaimedFresh, stampedInput, now);
                }
                continue;
            }

            if (string.Equals(current.ClaimedBookmarkId, bookmarkId, StringComparison.Ordinal)
                && current.ClaimedInputJson is not null)
            {
                return new BookmarkClaimResult(BookmarkClaimOutcome.ReplayedStoredClaim, current.ClaimedInputJson, now);
            }

            if (allowUnclaimedRecovery)
            {
                var acceptedAt = current.AcceptedAt ?? now;
                var stampedInput = string.IsNullOrEmpty(acceptedAtInputKey)
                    ? inputJson
                    : ClaimInputCodec.WithAcceptedAt(inputJson, acceptedAtInputKey, acceptedAt);
                var next = current with
                {
                    ClaimedBookmarkId = bookmarkId,
                    ClaimedInputJson = stampedInput,
                    AcceptedAt = acceptedAt,
                    NextTryAt = null,
                    Tries = 0,
                    UpdatedAt = now,
                };
                if (_entries.TryUpdate(instanceId, next, current))
                {
                    Interlocked.Increment(ref _mutationVersion);
                    return new BookmarkClaimResult(BookmarkClaimOutcome.ClaimedUnclaimedRecovery, stampedInput, now);
                }
                continue;
            }

            return new BookmarkClaimResult(BookmarkClaimOutcome.NotClaimed, DatabaseUtcNow: now);
        }
    }

    public Task ClearBookmarkClaimAsync(string instanceId, long generation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var now = _time.GetUtcNow();
        while (_entries.TryGetValue(instanceId, out var current) && current.Generation == generation)
        {
            var next = current with
            {
                ClaimedBookmarkId = null,
                ClaimedInputJson = null,
                AcceptedAt = null,
                NextTryAt = null,
                Tries = 0,
                UpdatedAt = now,
            };
            if (_entries.TryUpdate(instanceId, next, current))
            {
                Interlocked.Increment(ref _mutationVersion);
                break;
            }
        }
        return Task.CompletedTask;
    }

    public async Task ClearMissingInstanceClaimAsync(string instanceId, long generation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_instanceExists is not null && await _instanceExists(instanceId, ct).ConfigureAwait(false))
            return;
        while (_entries.TryGetValue(instanceId, out var current) && current.Generation == generation)
        {
            // Intentionally preserve UpdatedAt so missing-instance rows age out cleanly into pruning.
            var next = current with
            {
                ClaimedBookmarkId = null,
                ClaimedInputJson = null,
                AcceptedAt = null,
                DueAt = null,
                NextTryAt = null,
                Tries = 0,
            };
            if (_entries.TryUpdate(instanceId, next, current))
            {
                Interlocked.Increment(ref _mutationVersion);
                break;
            }
        }
    }

    public Task<bool> IsCurrentAsync(string instanceId, long generation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(_entries.TryGetValue(instanceId, out var current) && current.Generation == generation);
    }

    public Task<bool> HasStoredInputAsync(string instanceId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(HasStoredInput(instanceId));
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

    public Task<DateTimeOffset> GetCurrentTimeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(_time.GetUtcNow());
    }

    public Task<int> DeleteBookmarkRowDirectAsync(string instanceId, string bookmarkId, long generation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_entries.TryGetValue(instanceId, out var current) || current.Generation != generation)
            throw new RunClaimLostException(instanceId, generation, current?.Generation);
        return Task.FromResult(0);
    }

    public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueReceiptsAsync(
        TimeSpan grace,
        TimeSpan leaseDuration,
        int limit,
        IReadOnlyCollection<string>? excludeIds,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (limit <= 0) return Task.FromResult<IReadOnlyList<ClaimedSweepItem>>(Array.Empty<ClaimedSweepItem>());
        var excluded = excludeIds is { Count: > 0 } ? excludeIds.ToHashSet(StringComparer.Ordinal) : null;
        lock (_batchLock)
        {
            var now = _time.GetUtcNow();
            var acceptedBefore = now - (grace < TimeSpan.Zero ? TimeSpan.Zero : grace);
            var leaseUntil = now + leaseDuration;
            var picked = _entries
                .Where(kv => RunClaimPendingPredicate.IsPending(kv.Value.ClaimedBookmarkId, kv.Value.ClaimedInputJson)
                             && kv.Value.AcceptedAt is { } acc
                             && acc <= acceptedBefore
                             && (kv.Value.NextTryAt is null || kv.Value.NextTryAt <= now)
                             && (excluded is null || !excluded.Contains(kv.Key)))
                .OrderBy(kv => kv.Value.AcceptedAt)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Take(limit)
                .ToList();
            var items = new List<ClaimedSweepItem>(picked.Count);
            foreach (var (id, cur) in picked)
            {
                if (_entries.TryUpdate(id, cur with { NextTryAt = leaseUntil }, cur))
                    items.Add(new ClaimedSweepItem(id, leaseUntil));
            }
            return Task.FromResult<IReadOnlyList<ClaimedSweepItem>>(items);
        }
    }

    public Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueDeadlinesAsync(
        TimeSpan grace,
        TimeSpan leaseDuration,
        int limit,
        IReadOnlyCollection<string>? excludeIds,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (limit <= 0) return Task.FromResult<IReadOnlyList<ClaimedSweepItem>>(Array.Empty<ClaimedSweepItem>());
        var excluded = excludeIds is { Count: > 0 } ? excludeIds.ToHashSet(StringComparer.Ordinal) : null;
        lock (_batchLock)
        {
            var now = _time.GetUtcNow();
            var dueBefore = now - (grace < TimeSpan.Zero ? TimeSpan.Zero : grace);
            var leaseUntil = now + leaseDuration;
            var picked = _entries
                .Where(kv => kv.Value.DueAt is { } due
                             && due <= dueBefore
                             && (kv.Value.NextTryAt is null || kv.Value.NextTryAt <= now)
                             && (excluded is null || !excluded.Contains(kv.Key)))
                .OrderBy(kv => kv.Value.DueAt)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Take(limit)
                .ToList();
            var items = new List<ClaimedSweepItem>(picked.Count);
            foreach (var (id, cur) in picked)
            {
                if (_entries.TryUpdate(id, cur with { NextTryAt = leaseUntil }, cur))
                    items.Add(new ClaimedSweepItem(id, leaseUntil));
            }
            return Task.FromResult<IReadOnlyList<ClaimedSweepItem>>(items);
        }
    }

    public Task RecordSweepBackoffAsync(
        string instanceId, DateTimeOffset expectedLeaseUntil, TimeSpan baseDelay, TimeSpan maxDelay, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var now = _time.GetUtcNow();
        while (_entries.TryGetValue(instanceId, out var cur) && cur.NextTryAt == expectedLeaseUntil)
        {
            var tries = cur.Tries + 1;
            var factor = Math.Pow(2, Math.Min(tries - 1, 16));
            var delayMs = Math.Min(maxDelay.TotalMilliseconds, baseDelay.TotalMilliseconds * factor);
            var next = cur with { Tries = tries, NextTryAt = now + TimeSpan.FromMilliseconds(delayMs) };
            if (_entries.TryUpdate(instanceId, next, cur)) break;
        }
        return Task.CompletedTask;
    }

    public Task ReleaseSweepLeaseAsync(string instanceId, DateTimeOffset leaseUntil, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        while (_entries.TryGetValue(instanceId, out var cur) && cur.NextTryAt == leaseUntil)
        {
            if (_entries.TryUpdate(instanceId, cur with { NextTryAt = null }, cur)) break;
        }
        return Task.CompletedTask;
    }

    public Task SyncDueAtAsync(string instanceId, long generation, DateTimeOffset? dueAt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        while (_entries.TryGetValue(instanceId, out var cur))
        {
            if (generation > 0 && cur.Generation != generation) break;
            var changed = cur.DueAt != dueAt;
            var next = changed
                ? cur with { DueAt = dueAt, NextTryAt = null, Tries = 0 }
                : cur;
            if (!changed || _entries.TryUpdate(instanceId, next, cur)) break;
        }
        return Task.CompletedTask;
    }

    /// <summary>Test helper to sync in-memory <c>due_at</c> when an instance state is saved.</summary>
    public void SyncStateFromStore(string instanceId, WorkflowState? state)
    {
        var dueAt = WorkflowDelayDeadline.EarliestDueAt(state);
        var now = _time.GetUtcNow();
        _entries.AddOrUpdate(
            instanceId,
            _ => new Entry(1, null, null, now, DueAt: dueAt),
            (_, cur) => cur.DueAt != dueAt
                ? cur with { DueAt = dueAt, NextTryAt = null, Tries = 0 }
                : cur);
    }

    public Task BackfillDueAtAsync(string instanceId, DateTimeOffset dueAt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var now = _time.GetUtcNow();
        _entries.AddOrUpdate(
            instanceId,
            _ => new Entry(1, null, null, now, DueAt: dueAt),
            (_, cur) => cur.DueAt is null ? cur with { DueAt = dueAt } : cur);
        return Task.CompletedTask;
    }

    public Task BackfillAcceptedAtAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var (id, cur) in _entries.ToArray())
        {
            if (RunClaimPendingPredicate.IsPending(cur.ClaimedBookmarkId, cur.ClaimedInputJson)
                && cur.AcceptedAt is null)
            {
                _entries.TryUpdate(id, cur with { AcceptedAt = cur.UpdatedAt }, cur);
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>Optional test hook invoked whenever <see cref="GetBacklogSnapshotAsync"/> runs.</summary>
    internal Action? OnGetBacklogSnapshotForTesting { get; set; }

    public Task<ClaimBacklogSnapshot> GetBacklogSnapshotAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        OnGetBacklogSnapshotForTesting?.Invoke();
        var now = _time.GetUtcNow();
        long receipts = 0, overdue = 0;
        DateTimeOffset? oldestReceipt = null, oldestDue = null;
        foreach (var cur in _entries.Values)
        {
            if (RunClaimPendingPredicate.IsPending(cur.ClaimedBookmarkId, cur.ClaimedInputJson))
            {
                receipts++;
                var acc = cur.AcceptedAt ?? cur.UpdatedAt;
                if (oldestReceipt is null || acc < oldestReceipt.Value) oldestReceipt = acc;
            }
            if (cur.DueAt is { } due && due <= now)
            {
                overdue++;
                if (oldestDue is null || due < oldestDue.Value) oldestDue = due;
            }
        }
        return Task.FromResult(new ClaimBacklogSnapshot(receipts, oldestReceipt, overdue, oldestDue, now));
    }
}

/// <summary>
/// PostgreSQL durable claim fence and indexed deadline/receipt table
/// (<c>"Elsa"."tamma_brain_run_claims"</c>). Created/upgraded once at startup under a cross-cell
/// advisory lock; once ready, requires DML privileges only (<c>SELECT, INSERT, UPDATE, DELETE</c>).
/// </summary>
public sealed class PostgresRunClaimFence : IRunClaimFence
{
    public const string DefaultSchema = "Elsa";
    /// <summary>The id of the row the start-up check writes and rolls back. Never a run.</summary>
    public const string ProbeInstanceId = "__tamma_claim_probe__";

    public const string TableName = "tamma_brain_run_claims";
    public const string ReceiptsIndexName = "idx_tamma_brain_run_claims_receipts_v2";
    public const string DueIndexName = "idx_tamma_brain_run_claims_due";
    public const string SchemaLockName = "tamma:brain-cell:claim-schema";

    public static readonly TimeSpan DefaultTombstoneRetention = TimeSpan.FromDays(7);

    private static readonly Regex SafeIdentifier = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    private readonly string _connectionString;
    private readonly string _schema;
    private readonly string _qualifiedTable;
    private readonly string _instancesTable;
    private readonly string _bookmarksTable;
    private readonly string _ownersTable;
    private readonly string _acquireExistingSql;
    private readonly string _acquireCreateSql;
    private readonly string _updateExistingClaimSql;
    private readonly string _lockSingleClaimSql;
    private readonly string _deleteBookmarkSql;
    private readonly string _pruneOrphanBookmarksSql;
    private readonly string _storeClaimInputSql;
    private readonly string _clearClaimSql;
    private readonly string _clearMissingInstanceClaimSql;
    private readonly string _syncStateInTxSql;
    private readonly string _clearDeletedClaimsSql;
    private readonly string _checkSql;
    private readonly string _hasStoredInputSql;
    private readonly string _lockCheckSql;
    private readonly string _findPendingSql;
    private readonly string _snapshotRunningSql;
    private readonly string _snapshotByIdsSql;
    private readonly string _pruneSql;
    private readonly string _claimBatchReceiptsSql;
    private readonly string _claimBatchReceiptsWithOwnersSql;
    private readonly string _selectDueReceiptCandidatesSql;
    private readonly string _selectDueReceiptCandidatesWithOwnersSql;
    private readonly string _claimBatchDeadlinesSql;
    private readonly string _claimBatchDeadlinesWithOwnersSql;
    private readonly string _selectDueDeadlineCandidatesSql;
    private readonly string _selectDueDeadlineCandidatesWithOwnersSql;
    private readonly string _leaseSingleClaimSql;
    private readonly string _recordBackoffSql;
    private readonly string _releaseLeaseSql;
    private readonly string _syncDueAtSql;
    private readonly string _backfillDueAtSql;
    private readonly string _backfillAcceptedAtSql;
    private readonly string _backfillAcceptedAtWithOwnersSql;
    private readonly string _selectUnbackfilledAcceptedAtSql;
    private readonly string _selectUnbackfilledAcceptedAtWithOwnersSql;
    private readonly string _backfillSingleAcceptedAtSql;
    private readonly string _backlogSnapshotSql;
    private readonly string _backlogSnapshotWithOwnersSql;
    private readonly string _orderedSweepPageSql;
    private readonly string _orderedSweepMaxSql;
    private readonly string _orderedSweepCountSql;
    private readonly string _orderedSweepOffsetSql;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private readonly TaskCompletionSource _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool _allowLazyInit;
    private volatile bool _initialized;
    private volatile bool _ownersTablePresent;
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
        _ownersTable = $"\"{schema}\".\"{PostgresSeatErasureStore.OwnersTableName}\"";

        // Acquire never alters accepted_at, and never renews updated_at for a row whose instance is already missing.
        // Uses clock_timestamp() so post-lock acquisition timestamps are not anchored before row-lock waits.
        _acquireExistingSql = $"""
            INSERT INTO {_qualifiedTable} (instance_id, generation, updated_at)
            SELECT @id, 1, clock_timestamp()
            WHERE EXISTS (SELECT 1 FROM {_instancesTable} WHERE "Id" = @id)
               OR EXISTS (SELECT 1 FROM {_qualifiedTable} WHERE instance_id = @id)
            ON CONFLICT (instance_id) DO UPDATE
            SET generation = {_qualifiedTable}.generation + 1,
                updated_at = CASE
                    WHEN EXISTS (SELECT 1 FROM {_instancesTable} WHERE "Id" = @id) THEN clock_timestamp()
                    ELSE {_qualifiedTable}.updated_at
                END
            RETURNING generation, claimed_bookmark_id, claimed_input_json, clock_timestamp();
            """;

        _acquireCreateSql = $"""
            INSERT INTO {_qualifiedTable} (instance_id, generation, updated_at)
            VALUES (@id, 1, clock_timestamp())
            ON CONFLICT (instance_id) DO UPDATE
            SET generation = {_qualifiedTable}.generation + 1,
                updated_at = clock_timestamp()
            RETURNING generation, claimed_bookmark_id, claimed_input_json, clock_timestamp();
            """;

        // Used after _lockSingleClaimSql has already locked the existing claim row FOR UPDATE.
        // Preserves updated_at when the workflow instance is already missing (unless creating) so
        // missing-instance rows continue aging out into tombstone pruning.
        _updateExistingClaimSql = $"""
            UPDATE {_qualifiedTable}
            SET generation = generation + 1,
                updated_at = CASE
                    WHEN @createIfMissing OR EXISTS (SELECT 1 FROM {_instancesTable} WHERE "Id" = @id) THEN clock_timestamp()
                    ELSE {_qualifiedTable}.updated_at
                END
            WHERE instance_id = @id
            RETURNING generation, claimed_bookmark_id, claimed_input_json, clock_timestamp();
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
                accepted_at         = COALESCE(accepted_at, @acceptedAt),
                next_try_at         = NULL,
                tries               = 0,
                updated_at          = @acceptedAt
            WHERE instance_id = @id
              AND generation = @gen;
            """;

        _clearClaimSql = $"""
            UPDATE {_qualifiedTable}
            SET claimed_bookmark_id = NULL,
                claimed_input_json  = NULL,
                accepted_at         = NULL,
                next_try_at         = NULL,
                tries               = 0,
                updated_at          = NOW()
            WHERE instance_id = @id
              AND generation = @gen;
            """;

        _clearMissingInstanceClaimSql = $"""
            UPDATE {_qualifiedTable} c
            SET claimed_bookmark_id = NULL,
                claimed_input_json  = NULL,
                accepted_at         = NULL,
                due_at              = NULL,
                next_try_at         = NULL,
                tries               = 0
            WHERE c.instance_id = @id
              AND c.generation = @gen
              AND NOT EXISTS (
                  SELECT 1 FROM {_instancesTable} w WHERE w."Id" = c.instance_id
              );
            """;

        // Runs inside the exact same PostgreSQL transaction as WorkflowInstance save:
        // clears consumed pending receipt AND updates due_at atomically, resetting backoff
        // whenever due_at changed or a pending receipt was consumed.
        _syncStateInTxSql = $"""
            UPDATE {_qualifiedTable}
            SET claimed_bookmark_id = CASE
                    WHEN claimed_bookmark_id IS NOT NULL AND NOT (claimed_bookmark_id = ANY(@liveBms)) THEN NULL
                    ELSE claimed_bookmark_id
                END,
                claimed_input_json = CASE
                    WHEN claimed_bookmark_id IS NOT NULL AND NOT (claimed_bookmark_id = ANY(@liveBms)) THEN NULL
                    ELSE claimed_input_json
                END,
                accepted_at = CASE
                    WHEN claimed_bookmark_id IS NOT NULL AND NOT (claimed_bookmark_id = ANY(@liveBms)) THEN NULL
                    ELSE accepted_at
                END,
                due_at = @dueAt,
                next_try_at = CASE
                    WHEN (claimed_bookmark_id IS NOT NULL AND NOT (claimed_bookmark_id = ANY(@liveBms)))
                      OR (due_at IS DISTINCT FROM @dueAt) THEN NULL
                    ELSE next_try_at
                END,
                tries = CASE
                    WHEN (claimed_bookmark_id IS NOT NULL AND NOT (claimed_bookmark_id = ANY(@liveBms)))
                      OR (due_at IS DISTINCT FROM @dueAt) THEN 0
                    ELSE tries
                END,
                updated_at = NOW()
            WHERE instance_id = @id;
            """;

        _clearDeletedClaimsSql = $"""
            UPDATE {_qualifiedTable} c
            SET claimed_bookmark_id = NULL,
                claimed_input_json  = NULL,
                accepted_at         = NULL,
                due_at              = NULL,
                next_try_at         = NULL,
                tries               = 0,
                updated_at          = NOW()
            WHERE c.instance_id = ANY(@ids)
              AND (c.claimed_bookmark_id IS NOT NULL OR c.claimed_input_json IS NOT NULL OR c.due_at IS NOT NULL)
              AND NOT EXISTS (
                  SELECT 1 FROM {_instancesTable} w WHERE w."Id" = c.instance_id
              );
            """;

        _checkSql = $"""
            SELECT generation
            FROM {_qualifiedTable}
            WHERE instance_id = @id;
            """;

        _hasStoredInputSql = $"""
            SELECT EXISTS (
                SELECT 1 FROM {_qualifiedTable}
                WHERE instance_id = @id
                  AND {RunClaimPendingPredicate.SqlPredicate}
            );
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
              AND {RunClaimPendingPredicate.SqlPredicate};
            """;

        // Batched snapshot queries executed inside ONE REPEATABLE READ READ ONLY transaction.
        _snapshotRunningSql = $"""
            SELECT w."Id", w."DefinitionId", w."DefinitionVersionId", w."Version",
                   w."ParentWorkflowInstanceId", w."CorrelationId", w."Name",
                   w."Status", w."SubStatus", w."CreatedAt", w."UpdatedAt", w."FinishedAt",
                   w."Data", w."DataCompressionAlgorithm",
                   {RunClaimPendingPredicate.AliasedSqlPredicate} AS has_pending_claim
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
                   {RunClaimPendingPredicate.AliasedSqlPredicate} AS has_pending_claim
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

        var notPositivelyErasedSql = $"""
              AND NOT EXISTS (
                  SELECT 1 FROM {_ownersTable} o
                  WHERE o.instance_id = c.instance_id
                    AND o.erased_at IS NOT NULL
              )
            """;

        _claimBatchReceiptsSql = $"""
            WITH picked AS (
                SELECT c.instance_id
                FROM {_qualifiedTable} c
                WHERE {RunClaimPendingPredicate.AliasedSqlPredicate}
                  AND c.accepted_at IS NOT NULL
                  AND c.accepted_at <= NOW() - make_interval(secs => @graceSeconds)
                  AND (c.next_try_at IS NULL OR c.next_try_at <= NOW())
                  AND NOT (c.instance_id = ANY(@excludeIds))
                ORDER BY c.accepted_at ASC, c.instance_id ASC
                LIMIT @limit
                FOR UPDATE SKIP LOCKED
            )
            UPDATE {_qualifiedTable} c
            SET next_try_at = NOW() + make_interval(secs => @leaseSeconds)
            FROM picked
            WHERE c.instance_id = picked.instance_id
            RETURNING c.instance_id, c.next_try_at;
            """;

        _claimBatchReceiptsWithOwnersSql = $"""
            WITH picked AS (
                SELECT c.instance_id
                FROM {_qualifiedTable} c
                WHERE {RunClaimPendingPredicate.AliasedSqlPredicate}
                  AND c.accepted_at IS NOT NULL
                  AND c.accepted_at <= NOW() - make_interval(secs => @graceSeconds)
                  AND (c.next_try_at IS NULL OR c.next_try_at <= NOW())
                  AND NOT (c.instance_id = ANY(@excludeIds))
            {notPositivelyErasedSql}
                ORDER BY c.accepted_at ASC, c.instance_id ASC
                LIMIT @limit
                FOR UPDATE SKIP LOCKED
            )
            UPDATE {_qualifiedTable} c
            SET next_try_at = NOW() + make_interval(secs => @leaseSeconds)
            FROM picked
            WHERE c.instance_id = picked.instance_id
            RETURNING c.instance_id, c.next_try_at;
            """;

        _selectDueReceiptCandidatesSql = $"""
            SELECT c.instance_id
            FROM {_qualifiedTable} c
            WHERE {RunClaimPendingPredicate.AliasedSqlPredicate}
              AND c.accepted_at IS NOT NULL
              AND c.accepted_at <= NOW() - make_interval(secs => @graceSeconds)
              AND (c.next_try_at IS NULL OR c.next_try_at <= NOW())
              AND NOT (c.instance_id = ANY(@excludeIds))
            ORDER BY c.accepted_at ASC, c.instance_id ASC
            LIMIT @limit;
            """;

        _selectDueReceiptCandidatesWithOwnersSql = $"""
            SELECT c.instance_id
            FROM {_qualifiedTable} c
            WHERE {RunClaimPendingPredicate.AliasedSqlPredicate}
              AND c.accepted_at IS NOT NULL
              AND c.accepted_at <= NOW() - make_interval(secs => @graceSeconds)
              AND (c.next_try_at IS NULL OR c.next_try_at <= NOW())
              AND NOT (c.instance_id = ANY(@excludeIds))
            {notPositivelyErasedSql}
            ORDER BY c.accepted_at ASC, c.instance_id ASC
            LIMIT @limit;
            """;

        _claimBatchDeadlinesSql = $"""
            WITH picked AS (
                SELECT c.instance_id
                FROM {_qualifiedTable} c
                WHERE c.due_at IS NOT NULL
                  AND c.due_at <= NOW() - make_interval(secs => @graceSeconds)
                  AND (c.next_try_at IS NULL OR c.next_try_at <= NOW())
                  AND NOT (c.instance_id = ANY(@excludeIds))
                ORDER BY c.due_at ASC, c.instance_id ASC
                LIMIT @limit
                FOR UPDATE SKIP LOCKED
            )
            UPDATE {_qualifiedTable} c
            SET next_try_at = NOW() + make_interval(secs => @leaseSeconds)
            FROM picked
            WHERE c.instance_id = picked.instance_id
            RETURNING c.instance_id, c.next_try_at;
            """;

        _claimBatchDeadlinesWithOwnersSql = $"""
            WITH picked AS (
                SELECT c.instance_id
                FROM {_qualifiedTable} c
                WHERE c.due_at IS NOT NULL
                  AND c.due_at <= NOW() - make_interval(secs => @graceSeconds)
                  AND (c.next_try_at IS NULL OR c.next_try_at <= NOW())
                  AND NOT (c.instance_id = ANY(@excludeIds))
            {notPositivelyErasedSql}
                ORDER BY c.due_at ASC, c.instance_id ASC
                LIMIT @limit
                FOR UPDATE SKIP LOCKED
            )
            UPDATE {_qualifiedTable} c
            SET next_try_at = NOW() + make_interval(secs => @leaseSeconds)
            FROM picked
            WHERE c.instance_id = picked.instance_id
            RETURNING c.instance_id, c.next_try_at;
            """;

        _selectDueDeadlineCandidatesSql = $"""
            SELECT c.instance_id
            FROM {_qualifiedTable} c
            WHERE c.due_at IS NOT NULL
              AND c.due_at <= NOW() - make_interval(secs => @graceSeconds)
              AND (c.next_try_at IS NULL OR c.next_try_at <= NOW())
              AND NOT (c.instance_id = ANY(@excludeIds))
            ORDER BY c.due_at ASC, c.instance_id ASC
            LIMIT @limit;
            """;

        _selectDueDeadlineCandidatesWithOwnersSql = $"""
            SELECT c.instance_id
            FROM {_qualifiedTable} c
            WHERE c.due_at IS NOT NULL
              AND c.due_at <= NOW() - make_interval(secs => @graceSeconds)
              AND (c.next_try_at IS NULL OR c.next_try_at <= NOW())
              AND NOT (c.instance_id = ANY(@excludeIds))
            {notPositivelyErasedSql}
            ORDER BY c.due_at ASC, c.instance_id ASC
            LIMIT @limit;
            """;

        _leaseSingleClaimSql = $"""
            WITH picked AS (
                SELECT instance_id
                FROM {_qualifiedTable}
                WHERE instance_id = @id
                  AND (next_try_at IS NULL OR next_try_at <= NOW())
                FOR UPDATE SKIP LOCKED
            )
            UPDATE {_qualifiedTable} c
            SET next_try_at = NOW() + make_interval(secs => @leaseSeconds)
            FROM picked
            WHERE c.instance_id = picked.instance_id
            RETURNING c.instance_id, c.next_try_at;
            """;

        _recordBackoffSql = $"""
            UPDATE {_qualifiedTable}
            SET tries = tries + 1,
                next_try_at = NOW() + make_interval(secs => LEAST(@maxSeconds, @baseSeconds * power(2, LEAST(tries, 16))))
            WHERE instance_id = @id
              AND next_try_at = @expectedLeaseUntil;
            """;

        _releaseLeaseSql = $"""
            UPDATE {_qualifiedTable}
            SET next_try_at = NULL
            WHERE instance_id = @id
              AND next_try_at = @leaseUntil;
            """;

        _syncDueAtSql = $"""
            UPDATE {_qualifiedTable}
            SET due_at = @dueAt,
                next_try_at = CASE WHEN due_at IS DISTINCT FROM @dueAt THEN NULL ELSE next_try_at END,
                tries = CASE WHEN due_at IS DISTINCT FROM @dueAt THEN 0 ELSE tries END
            WHERE instance_id = @id
              AND generation = @gen;
            """;

        _backfillDueAtSql = $"""
            INSERT INTO {_qualifiedTable} (instance_id, generation, due_at, updated_at)
            VALUES (@id, 1, @dueAt, NOW())
            ON CONFLICT (instance_id) DO UPDATE
            SET due_at = COALESCE({_qualifiedTable}.due_at, EXCLUDED.due_at);
            """;

        _backfillAcceptedAtSql = $"""
            UPDATE {_qualifiedTable} c
            SET accepted_at = c.updated_at
            WHERE {RunClaimPendingPredicate.AliasedSqlPredicate}
              AND c.accepted_at IS NULL;
            """;

        _backfillAcceptedAtWithOwnersSql = $"""
            UPDATE {_qualifiedTable} c
            SET accepted_at = c.updated_at
            WHERE {RunClaimPendingPredicate.AliasedSqlPredicate}
              AND c.accepted_at IS NULL
            {notPositivelyErasedSql};
            """;

        _selectUnbackfilledAcceptedAtSql = $"""
            SELECT c.instance_id
            FROM {_qualifiedTable} c
            WHERE {RunClaimPendingPredicate.AliasedSqlPredicate}
              AND c.accepted_at IS NULL
              AND (@afterId IS NULL OR c.instance_id > @afterId)
            ORDER BY c.instance_id ASC
            LIMIT @limit;
            """;

        _selectUnbackfilledAcceptedAtWithOwnersSql = $"""
            SELECT c.instance_id
            FROM {_qualifiedTable} c
            WHERE {RunClaimPendingPredicate.AliasedSqlPredicate}
              AND c.accepted_at IS NULL
              AND (@afterId IS NULL OR c.instance_id > @afterId)
            {notPositivelyErasedSql}
            ORDER BY c.instance_id ASC
            LIMIT @limit;
            """;

        _backfillSingleAcceptedAtSql = $"""
            UPDATE {_qualifiedTable}
            SET accepted_at = updated_at
            WHERE instance_id = @id
              AND {RunClaimPendingPredicate.SqlPredicate}
              AND accepted_at IS NULL;
            """;

        _backlogSnapshotSql = $"""
            SELECT
                (SELECT COUNT(*) FROM {_qualifiedTable} c
                 WHERE {RunClaimPendingPredicate.AliasedSqlPredicate}),
                (SELECT MIN(COALESCE(c.accepted_at, c.updated_at)) FROM {_qualifiedTable} c
                 WHERE {RunClaimPendingPredicate.AliasedSqlPredicate}),
                (SELECT COUNT(*) FROM {_qualifiedTable} c
                 WHERE c.due_at IS NOT NULL AND c.due_at <= NOW()),
                (SELECT MIN(c.due_at) FROM {_qualifiedTable} c
                 WHERE c.due_at IS NOT NULL AND c.due_at <= NOW()),
                NOW();
            """;

        _backlogSnapshotWithOwnersSql = $"""
            SELECT
                (SELECT COUNT(*) FROM {_qualifiedTable} c
                 WHERE {RunClaimPendingPredicate.AliasedSqlPredicate}
            {notPositivelyErasedSql}),
                (SELECT MIN(COALESCE(c.accepted_at, c.updated_at)) FROM {_qualifiedTable} c
                 WHERE {RunClaimPendingPredicate.AliasedSqlPredicate}
            {notPositivelyErasedSql}),
                (SELECT COUNT(*) FROM {_qualifiedTable} c
                 WHERE c.due_at IS NOT NULL AND c.due_at <= NOW()
            {notPositivelyErasedSql}),
                (SELECT MIN(c.due_at) FROM {_qualifiedTable} c
                 WHERE c.due_at IS NOT NULL AND c.due_at <= NOW()
            {notPositivelyErasedSql}),
                NOW();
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

            // Check first without running DDL so a DML-only role succeeds once the schema is in place.
            if (await TableReadyAsync(conn, ct).ConfigureAwait(false))
            {
                await VerifyWriteAccessAsync(conn, ct).ConfigureAwait(false);
                _failureReason = null;
                _initialized = true;
                _readyTcs.TrySetResult();
                return;
            }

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
                    if (!await SchemaExistsAsync(conn, ct).ConfigureAwait(false))
                    {
                        await using var createSchema = new NpgsqlCommand($"CREATE SCHEMA \"{_schema}\";", conn);
                        await createSchema.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }

                    await using var createTable = new NpgsqlCommand($"""
                        CREATE TABLE {_qualifiedTable} (
                            instance_id         TEXT PRIMARY KEY,
                            generation          BIGINT NOT NULL DEFAULT 1,
                            claimed_bookmark_id TEXT NULL,
                            claimed_input_json  TEXT NULL,
                            due_at              TIMESTAMPTZ NULL,
                            accepted_at         TIMESTAMPTZ NULL,
                            next_try_at         TIMESTAMPTZ NULL,
                            tries               INTEGER NOT NULL DEFAULT 0,
                            updated_at          TIMESTAMPTZ NOT NULL DEFAULT NOW()
                        );
                        CREATE INDEX IF NOT EXISTS idx_{TableName}_updated_at
                            ON {_qualifiedTable} (updated_at);
                        CREATE INDEX IF NOT EXISTS {ReceiptsIndexName}
                            ON {_qualifiedTable} (accepted_at)
                            WHERE claimed_input_json IS NOT NULL;
                        CREATE INDEX IF NOT EXISTS {DueIndexName}
                            ON {_qualifiedTable} (due_at)
                            WHERE due_at IS NOT NULL;
                        """, conn);
                    await createTable.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    await using var alterTable = new NpgsqlCommand($"""
                        ALTER TABLE {_qualifiedTable} ADD COLUMN IF NOT EXISTS claimed_bookmark_id TEXT NULL;
                        ALTER TABLE {_qualifiedTable} ADD COLUMN IF NOT EXISTS claimed_input_json TEXT NULL;
                        ALTER TABLE {_qualifiedTable} ADD COLUMN IF NOT EXISTS due_at TIMESTAMPTZ NULL;
                        ALTER TABLE {_qualifiedTable} ADD COLUMN IF NOT EXISTS accepted_at TIMESTAMPTZ NULL;
                        ALTER TABLE {_qualifiedTable} ADD COLUMN IF NOT EXISTS next_try_at TIMESTAMPTZ NULL;
                        ALTER TABLE {_qualifiedTable} ADD COLUMN IF NOT EXISTS tries INTEGER NOT NULL DEFAULT 0;
                        CREATE INDEX IF NOT EXISTS {ReceiptsIndexName}
                            ON {_qualifiedTable} (accepted_at)
                            WHERE claimed_input_json IS NOT NULL;
                        CREATE INDEX IF NOT EXISTS {DueIndexName}
                            ON {_qualifiedTable} (due_at)
                            WHERE due_at IS NOT NULL;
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
                catch { }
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
                INSERT INTO {_qualifiedTable}
                    (instance_id, generation, claimed_bookmark_id, claimed_input_json, due_at, accepted_at, next_try_at, tries, updated_at)
                VALUES ('{ProbeInstanceId}', 1, NULL, NULL, NULL, NULL, NULL, 0, NOW())
                ON CONFLICT (instance_id) DO UPDATE
                SET generation = {_qualifiedTable}.generation + 1,
                    due_at = EXCLUDED.due_at,
                    accepted_at = EXCLUDED.accepted_at,
                    next_try_at = EXCLUDED.next_try_at,
                    tries = EXCLUDED.tries,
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
            SELECT (
                SELECT COUNT(*) = 6
                FROM information_schema.columns
                WHERE table_schema = @schema
                  AND table_name = @table
                  AND column_name IN ('claimed_bookmark_id', 'claimed_input_json', 'due_at', 'accepted_at', 'next_try_at', 'tries')
            ) AND EXISTS (
                SELECT 1
                FROM pg_indexes
                WHERE schemaname = @schema
                  AND tablename = @table
                  AND indexname = @receiptIdx
            ) AND EXISTS (
                SELECT 1
                FROM pg_indexes
                WHERE schemaname = @schema
                  AND tablename = @table
                  AND indexname = @dueIdx
            );
            """, conn);
        cmd.Parameters.AddWithValue("schema", _schema);
        cmd.Parameters.AddWithValue("table", TableName);
        cmd.Parameters.AddWithValue("receiptIdx", ReceiptsIndexName);
        cmd.Parameters.AddWithValue("dueIdx", DueIndexName);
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
                if (exists)
                    cmd.Parameters.AddWithValue("createIfMissing", createIfMissing);
                await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var gen = reader.GetInt64(0);
                    var prevBm = reader.IsDBNull(1) ? null : reader.GetString(1);
                    var prevInput = reader.IsDBNull(2) ? null : reader.GetString(2);
                    var dbNow = reader.GetFieldValue<DateTimeOffset>(3);
                    result = new RunClaimAcquisition(gen, prevBm, prevInput, dbNow);
                }
            }

            if (result is not null && !exists)
            {
                // On the insert-or-conflict path, read clock_timestamp() after the statement finishes so
                // concurrent-insert contention cannot anchor DatabaseUtcNow before the lock wait ended.
                await using var clockCmd = new NpgsqlCommand("SELECT clock_timestamp();", conn, tx);
                await using var clockReader = await clockCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await clockReader.ReadAsync(ct).ConfigureAwait(false))
                    result = result with { DatabaseUtcNow = clockReader.GetFieldValue<DateTimeOffset>(0) };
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
        CancellationToken ct,
        string? acceptedAtInputKey = null)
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
            DateTimeOffset dbNow;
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

            // Read clock_timestamp() in its own statement AFTER FOR UPDATE returns: PostgreSQL
            // evaluates SELECT target expressions before LockRows blocks on a contended row.
            await using (var clockCmd = new NpgsqlCommand("SELECT clock_timestamp();", conn, tx))
            await using (var clockReader = await clockCmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                await clockReader.ReadAsync(ct).ConfigureAwait(false);
                dbNow = clockReader.GetFieldValue<DateTimeOffset>(0);
            }

            int deleted;
            await using (var delCmd = new NpgsqlCommand(_deleteBookmarkSql, conn, tx))
            {
                delCmd.Parameters.AddWithValue("bm", bookmarkId);
                delCmd.Parameters.AddWithValue("id", instanceId);
                deleted = await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (deleted > 0)
            {
                var stampedInput = string.IsNullOrEmpty(acceptedAtInputKey)
                    ? inputJson
                    : ClaimInputCodec.WithAcceptedAt(inputJson, acceptedAtInputKey, dbNow);
                await using var updCmd = new NpgsqlCommand(_storeClaimInputSql, conn, tx);
                updCmd.Parameters.AddWithValue("id", instanceId);
                updCmd.Parameters.AddWithValue("gen", generation);
                updCmd.Parameters.AddWithValue("bm", bookmarkId);
                updCmd.Parameters.AddWithValue("input", stampedInput);
                updCmd.Parameters.AddWithValue("acceptedAt", NpgsqlDbType.TimestampTz, dbNow.UtcDateTime);
                if (await updCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
                    throw new RunClaimLostException(instanceId, generation);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return new BookmarkClaimResult(BookmarkClaimOutcome.ClaimedFresh, stampedInput, dbNow);
            }

            if (string.Equals(existingBm, bookmarkId, StringComparison.Ordinal) && existingInput is not null)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return new BookmarkClaimResult(BookmarkClaimOutcome.ReplayedStoredClaim, existingInput, dbNow);
            }

            if (allowUnclaimedRecovery)
            {
                var stampedInput = string.IsNullOrEmpty(acceptedAtInputKey)
                    ? inputJson
                    : ClaimInputCodec.WithAcceptedAt(inputJson, acceptedAtInputKey, dbNow);
                await using var updCmd = new NpgsqlCommand(_storeClaimInputSql, conn, tx);
                updCmd.Parameters.AddWithValue("id", instanceId);
                updCmd.Parameters.AddWithValue("gen", generation);
                updCmd.Parameters.AddWithValue("bm", bookmarkId);
                updCmd.Parameters.AddWithValue("input", stampedInput);
                updCmd.Parameters.AddWithValue("acceptedAt", NpgsqlDbType.TimestampTz, dbNow.UtcDateTime);
                if (await updCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
                    throw new RunClaimLostException(instanceId, generation);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return new BookmarkClaimResult(BookmarkClaimOutcome.ClaimedUnclaimedRecovery, stampedInput, dbNow);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new BookmarkClaimResult(BookmarkClaimOutcome.NotClaimed, DatabaseUtcNow: dbNow);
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

    public async Task ClearMissingInstanceClaimAsync(string instanceId, long generation, CancellationToken ct)
    {
        await EnsureReadyForRequestAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_clearMissingInstanceClaimSql, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        cmd.Parameters.AddWithValue("gen", generation);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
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

    public async Task<bool> HasStoredInputAsync(string instanceId, CancellationToken ct)
    {
        await EnsureReadyForRequestAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_hasStoredInputSql, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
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

    public async Task<DateTimeOffset> GetCurrentTimeAsync(CancellationToken ct)
    {
        await EnsureReadyForRequestAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("SELECT NOW();", conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        return reader.GetFieldValue<DateTimeOffset>(0);
    }

    public async Task<int> DeleteBookmarkRowDirectAsync(string instanceId, string bookmarkId, long generation, CancellationToken ct)
    {
        await EnsureReadyForRequestAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            long currentGen;
            await using (var lockCmd = new NpgsqlCommand(_lockSingleClaimSql, conn, tx))
            {
                lockCmd.Parameters.AddWithValue("id", instanceId);
                await using var reader = await lockCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                    throw new RunClaimLostException(instanceId, generation);
                currentGen = reader.GetInt64(0);
            }
            if (currentGen != generation)
                throw new RunClaimLostException(instanceId, generation, currentGen);

            await using var delCmd = new NpgsqlCommand(_deleteBookmarkSql, conn, tx);
            delCmd.Parameters.AddWithValue("bm", bookmarkId);
            delCmd.Parameters.AddWithValue("id", instanceId);
            var deleted = await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return deleted;
        }
        catch
        {
            try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }
    }

    private async Task<bool> HasOwnersTableAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        if (_ownersTablePresent) return true;
        await using var cmd = new NpgsqlCommand("SELECT to_regclass(@tbl) IS NOT NULL;", conn);
        cmd.Parameters.AddWithValue("tbl", _ownersTable);
        var present = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
        if (present) _ownersTablePresent = true;
        return present;
    }

    public async Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueReceiptsAsync(
        TimeSpan grace,
        TimeSpan leaseDuration,
        int limit,
        IReadOnlyCollection<string>? excludeIds,
        CancellationToken ct)
    {
        if (limit <= 0) return Array.Empty<ClaimedSweepItem>();
        await EnsureReadyForRequestAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        var hasOwners = await HasOwnersTableAsync(conn, ct).ConfigureAwait(false);
        return await ClaimBatchCoreAsync(
            conn,
            batchSql: hasOwners ? _claimBatchReceiptsWithOwnersSql : _claimBatchReceiptsSql,
            candidatesSql: hasOwners ? _selectDueReceiptCandidatesWithOwnersSql : _selectDueReceiptCandidatesSql,
            grace, leaseDuration, limit, excludeIds, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchDueDeadlinesAsync(
        TimeSpan grace,
        TimeSpan leaseDuration,
        int limit,
        IReadOnlyCollection<string>? excludeIds,
        CancellationToken ct)
    {
        if (limit <= 0) return Array.Empty<ClaimedSweepItem>();
        await EnsureReadyForRequestAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        var hasOwners = await HasOwnersTableAsync(conn, ct).ConfigureAwait(false);
        return await ClaimBatchCoreAsync(
            conn,
            batchSql: hasOwners ? _claimBatchDeadlinesWithOwnersSql : _claimBatchDeadlinesSql,
            candidatesSql: hasOwners ? _selectDueDeadlineCandidatesWithOwnersSql : _selectDueDeadlineCandidatesSql,
            grace, leaseDuration, limit, excludeIds, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<ClaimedSweepItem>> ClaimBatchCoreAsync(
        NpgsqlConnection conn,
        string batchSql,
        string candidatesSql,
        TimeSpan grace,
        TimeSpan leaseDuration,
        int limit,
        IReadOnlyCollection<string>? excludeIds,
        CancellationToken ct)
    {
        var graceSecs = Math.Max(0d, grace.TotalSeconds);
        var leaseSecs = Math.Max(1d, leaseDuration.TotalSeconds);
        var excluded = excludeIds is { Count: > 0 } ? excludeIds.ToArray() : Array.Empty<string>();
        try
        {
            await using var cmd = new NpgsqlCommand(batchSql, conn);
            cmd.Parameters.AddWithValue("graceSeconds", graceSecs);
            cmd.Parameters.AddWithValue("leaseSeconds", leaseSecs);
            cmd.Parameters.AddWithValue("excludeIds", excluded);
            cmd.Parameters.AddWithValue("limit", limit);
            var items = new List<ClaimedSweepItem>(Math.Min(limit, 64));
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                items.Add(new ClaimedSweepItem(reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1)));
            return items;
        }
        catch (Exception ex) when (SeatErasureErrors.IsInstanceErased(ex))
        {
            // One failing row (e.g. missing owner or concurrent erase) must not obstruct healthy rows behind it.
            var candidates = new List<string>();
            await using (var selCmd = new NpgsqlCommand(candidatesSql, conn))
            {
                selCmd.Parameters.AddWithValue("graceSeconds", graceSecs);
                selCmd.Parameters.AddWithValue("excludeIds", excluded);
                selCmd.Parameters.AddWithValue("limit", Math.Max(limit * 4, 8));
                await using var selReader = await selCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await selReader.ReadAsync(ct).ConfigureAwait(false))
                    candidates.Add(selReader.GetString(0));
            }

            var results = new List<ClaimedSweepItem>(candidates.Count);
            var leased = 0;
            foreach (var id in candidates)
            {
                if (leased >= limit) break;
                try
                {
                    await using var oneCmd = new NpgsqlCommand(_leaseSingleClaimSql, conn);
                    oneCmd.Parameters.AddWithValue("id", id);
                    oneCmd.Parameters.AddWithValue("leaseSeconds", leaseSecs);
                    await using var oneReader = await oneCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    if (await oneReader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        results.Add(new ClaimedSweepItem(oneReader.GetString(0), oneReader.GetFieldValue<DateTimeOffset>(1)));
                        leased++;
                    }
                }
                catch (Exception rowEx) when (SeatErasureErrors.IsInstanceErased(rowEx))
                {
                    results.Add(new ClaimedSweepItem(id, DateTimeOffset.MinValue, Rejected: true));
                }
            }
            return results;
        }
    }

    public async Task RecordSweepBackoffAsync(
        string instanceId, DateTimeOffset expectedLeaseUntil, TimeSpan baseDelay, TimeSpan maxDelay, CancellationToken ct)
    {
        await EnsureReadyForRequestAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_recordBackoffSql, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        cmd.Parameters.AddWithValue("expectedLeaseUntil", expectedLeaseUntil.UtcDateTime);
        cmd.Parameters.AddWithValue("baseSeconds", Math.Max(0.1, baseDelay.TotalSeconds));
        cmd.Parameters.AddWithValue("maxSeconds", Math.Max(baseDelay.TotalSeconds, maxDelay.TotalSeconds));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task ReleaseSweepLeaseAsync(string instanceId, DateTimeOffset leaseUntil, CancellationToken ct)
    {
        await EnsureReadyForRequestAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_releaseLeaseSql, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        cmd.Parameters.AddWithValue("leaseUntil", leaseUntil.UtcDateTime);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task SyncDueAtAsync(string instanceId, long generation, DateTimeOffset? dueAt, CancellationToken ct)
    {
        await EnsureReadyForRequestAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_syncDueAtSql, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        cmd.Parameters.AddWithValue("gen", generation);
        cmd.Parameters.AddWithValue("dueAt", NpgsqlDbType.TimestampTz, (object?)dueAt?.UtcDateTime ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task BackfillDueAtAsync(string instanceId, DateTimeOffset dueAt, CancellationToken ct)
    {
        await EnsureReadyForRequestAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_backfillDueAtSql, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        cmd.Parameters.AddWithValue("dueAt", dueAt.UtcDateTime);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task BackfillAcceptedAtAsync(CancellationToken ct)
    {
        await EnsureReadyForRequestAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        var hasOwners = await HasOwnersTableAsync(conn, ct).ConfigureAwait(false);
        try
        {
            await using var cmd = new NpgsqlCommand(
                hasOwners ? _backfillAcceptedAtWithOwnersSql : _backfillAcceptedAtSql, conn);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (SeatErasureErrors.IsInstanceErased(ex))
        {
            // Fall back to bounded per-row updates so one missing-owner or concurrently erased row
            // never prevents backfilling the remaining healthy rows.
            string? afterId = null;
            const int batchSize = 200;
            var selectSql = hasOwners ? _selectUnbackfilledAcceptedAtWithOwnersSql : _selectUnbackfilledAcceptedAtSql;
            while (true)
            {
                var ids = new List<string>(batchSize);
                await using (var selCmd = new NpgsqlCommand(selectSql, conn))
                {
                    selCmd.Parameters.AddWithValue("afterId", NpgsqlDbType.Text, (object?)afterId ?? DBNull.Value);
                    selCmd.Parameters.AddWithValue("limit", batchSize);
                    await using var reader = await selCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                        ids.Add(reader.GetString(0));
                }
                if (ids.Count == 0) break;
                afterId = ids[^1];
                foreach (var id in ids)
                {
                    try
                    {
                        await using var oneCmd = new NpgsqlCommand(_backfillSingleAcceptedAtSql, conn);
                        oneCmd.Parameters.AddWithValue("id", id);
                        await oneCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                    catch (Exception rowEx) when (SeatErasureErrors.IsInstanceErased(rowEx))
                    {
                        // Skip this rejected row and continue backfilling the rest.
                    }
                }
                if (ids.Count < batchSize) break;
            }
        }
    }

    public async Task<ClaimBacklogSnapshot> GetBacklogSnapshotAsync(CancellationToken ct)
    {
        await EnsureReadyForRequestAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        var hasOwners = await HasOwnersTableAsync(conn, ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            hasOwners ? _backlogSnapshotWithOwnersSql : _backlogSnapshotSql, conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            return new ClaimBacklogSnapshot(0, null, 0, null);
        return new ClaimBacklogSnapshot(
            UnsettledReceipts: reader.GetInt64(0),
            OldestReceiptAt: reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1),
            OverdueDeadlines: reader.GetInt64(2),
            OldestDeadlineAt: reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3),
            AsOf: reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4));
    }

    internal sealed record InstanceSaveState(string[] LiveBookmarks, DateTimeOffset? DueAt);

    internal static async Task VerifyInTransactionAsync(
        DbConnection connection, DbTransaction transaction, IReadOnlyList<RunClaimLease> leases, CancellationToken ct,
        IReadOnlyDictionary<string, InstanceSaveState>? savedInstances = null)
    {
        if (leases.Count == 0) return;
        ct.ThrowIfCancellationRequested();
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

        if (savedInstances is { Count: > 0 })
        {
            var syncSql = pgFence?._syncStateInTxSql
                ?? $"""
                    UPDATE "{DefaultSchema}"."{TableName}"
                    SET claimed_bookmark_id = CASE
                            WHEN claimed_bookmark_id IS NOT NULL AND NOT (claimed_bookmark_id = ANY(@liveBms)) THEN NULL
                            ELSE claimed_bookmark_id
                        END,
                        claimed_input_json = CASE
                            WHEN claimed_bookmark_id IS NOT NULL AND NOT (claimed_bookmark_id = ANY(@liveBms)) THEN NULL
                            ELSE claimed_input_json
                        END,
                        accepted_at = CASE
                            WHEN claimed_bookmark_id IS NOT NULL AND NOT (claimed_bookmark_id = ANY(@liveBms)) THEN NULL
                            ELSE accepted_at
                        END,
                        due_at = @dueAt,
                        next_try_at = CASE
                            WHEN (claimed_bookmark_id IS NOT NULL AND NOT (claimed_bookmark_id = ANY(@liveBms)))
                              OR (due_at IS DISTINCT FROM @dueAt) THEN NULL
                            ELSE next_try_at
                        END,
                        tries = CASE
                            WHEN (claimed_bookmark_id IS NOT NULL AND NOT (claimed_bookmark_id = ANY(@liveBms)))
                              OR (due_at IS DISTINCT FROM @dueAt) THEN 0
                            ELSE tries
                        END,
                        updated_at = NOW()
                    WHERE instance_id = @id;
                    """;
            foreach (var (id, saved) in savedInstances)
            {
                if (!expected.ContainsKey(id)) continue;
                await using var syncCmd = new NpgsqlCommand(syncSql, npgsqlConn, npgsqlTx);
                syncCmd.Parameters.AddWithValue("id", id);
                syncCmd.Parameters.AddWithValue("liveBms", saved.LiveBookmarks);
                syncCmd.Parameters.AddWithValue("dueAt", NpgsqlDbType.TimestampTz, (object?)saved.DueAt?.UtcDateTime ?? DBNull.Value);
                await syncCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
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
                    accepted_at         = NULL,
                    due_at              = NULL,
                    next_try_at         = NULL,
                    tries               = 0,
                    updated_at          = NOW()
                WHERE c.instance_id = ANY(@ids)
                  AND (c.claimed_bookmark_id IS NOT NULL OR c.claimed_input_json IS NOT NULL OR c.due_at IS NOT NULL)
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
        IReadOnlyDictionary<string, InstanceSaveState>? savedInstances = null)
        => VerifyInTransactionAsync(connection, transaction, leases, CancellationToken.None, savedInstances).GetAwaiter().GetResult();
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

    public static string WithAcceptedAt(string inputJson, string acceptedAtKey, DateTimeOffset acceptedAt)
    {
        var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(inputJson) ?? new();
        raw[acceptedAtKey] = acceptedAt.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var canonical = new SortedDictionary<string, string>(raw, StringComparer.Ordinal);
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

/// <summary>Outcome of settling a pending receipt on entry to a locked run.</summary>
public enum StoredReceiptStatus
{
    /// <summary>No pending receipt was present.</summary>
    None,
    /// <summary>The pending receipt was resumed and proven consumed (bookmark gone and receipt data cleared).</summary>
    Done,
    /// <summary>A pending receipt exists but could not be settled or proven consumed; caller must stop and retry later.</summary>
    Deferred,
}

/// <summary>Details of a settled pending receipt.</summary>
internal sealed record SettledStoredReceipt(string BookmarkId, string StoredInputJson);

/// <summary>Outcome returned by <see cref="StoredReceiptSettler.SettleIfPendingAsync"/>.</summary>
internal sealed record StoredReceiptSettleResult(
    WorkflowState State,
    StoredReceiptStatus Status,
    SettledStoredReceipt? Settled = null);

/// <summary>
/// Thrown under an instance lock when a pending receipt or child cancel cannot proceed locally
/// because this instance or an ancestor has a pending cancel (carrying <see cref="HighestMarkedId"/>)
/// or ancestry could not be verified (<see cref="HighestMarkedId"/> is <c>null</c>).
/// Callers catch this outside the child lock so parent-before-child lock order is preserved.
/// </summary>
internal sealed class StoredClaimBlockedByCancelException(string? highestMarkedId)
    : Exception(highestMarkedId is not null
        ? $"Pending receipt blocked by pending cancel on '{highestMarkedId}'."
        : "Pending receipt blocked by unresolved ancestry.")
{
    public string? HighestMarkedId { get; } = highestMarkedId;
}

/// <summary>
/// Settles any pending receipt recorded in the run's claim row.
/// Called ONLY from the single lock+load entry point so no path can forget it.
///
/// <para>Rules:</para>
/// <list type="bullet">
///   <item>Checks cancellation ancestry first when <paramref name="instances"/> is supplied so a
///     pending receipt never executes under a marked, half-cancelled, ended, or unresolved ancestor.</item>
///   <item>A run whose claimed bookmark is missing while receipt data is still present returns
///     <see cref="StoredReceiptStatus.Deferred"/> (never <c>None</c>) unless cleanly finished with
///     that bookmark already absent.</item>
///   <item>A run whose claimed bookmark is not resumable yet returns
///     <see cref="StoredReceiptStatus.Deferred"/>.</item>
///   <item><see cref="StoredReceiptStatus.Done"/> requires both proofs: the freshly loaded state
///     no longer holds the bookmark AND the claim's receipt data is cleared.</item>
/// </list>
/// </summary>
internal static class StoredReceiptSettler
{
    public static bool HasPending(string instanceId)
        => WorkflowRunClaimContext.CurrentLeaseFor(instanceId) is { } lease
           && RunClaimPendingPredicate.IsPending(lease.PreviousClaimedBookmarkId, lease.PreviousClaimedInputJson);

    public static async Task<StoredReceiptSettleResult> SettleIfPendingAsync(
        IWorkflowClient client,
        WorkflowState state,
        IBookmarkStore? bookmarks,
        CancellationToken ct,
        bool pruneOrphans = true,
        IWorkflowInstanceStore? instances = null)
    {
        var lease = WorkflowRunClaimContext.CurrentLeaseFor(state.Id);
        if (lease is null
            || (string.IsNullOrEmpty(lease.PreviousClaimedBookmarkId) && string.IsNullOrEmpty(lease.PreviousClaimedInputJson)))
            return new StoredReceiptSettleResult(state, StoredReceiptStatus.None);

        // Missing bookmark id or receipt data -> deferred, never silently cleared.
        if (string.IsNullOrEmpty(lease.PreviousClaimedBookmarkId) || string.IsNullOrEmpty(lease.PreviousClaimedInputJson))
            return new StoredReceiptSettleResult(state, StoredReceiptStatus.Deferred);

        var claimedBm = lease.PreviousClaimedBookmarkId;
        var storedJson = lease.PreviousClaimedInputJson;
        var bookmarkPresent = state.Bookmarks.Any(b => string.Equals(b.Id, claimedBm, StringComparison.Ordinal));

        // Finished alone is no proof: only clear a residual claim when cleanly finished (not half-cancelled)
        // and the claimed bookmark is already absent.
        if (state.Status == WorkflowStatus.Finished && !ElsaBrainCellBridgeService.IsHalfCancelled(state))
        {
            if (bookmarkPresent)
                return new StoredReceiptSettleResult(state, StoredReceiptStatus.Deferred);
            await lease.Fence.ClearBookmarkClaimAsync(state.Id, lease.Generation, CancellationToken.None).ConfigureAwait(false);
            await lease.Fence.SyncDueAtAsync(state.Id, lease.Generation, null, CancellationToken.None).ConfigureAwait(false);
            if (await lease.Fence.HasStoredInputAsync(state.Id, ct).ConfigureAwait(false))
                return new StoredReceiptSettleResult(state, StoredReceiptStatus.Deferred);
            return new StoredReceiptSettleResult(state, StoredReceiptStatus.None);
        }

        // Verify cancellation ancestry before settling so a pending receipt never runs under a
        // cancel-requested, half-cancelled, ended, or unresolved ancestor.
        if (instances is not null && SeatErasureKeys.IsBrainInstanceId(state.Id))
        {
            var ancestry = await ElsaBrainCellBridgeService.InspectAncestryAsync(instances, state, ct).ConfigureAwait(false);
            if (ancestry.Outcome != ElsaBrainCellBridgeService.AncestryOutcome.Clear)
                throw new StoredClaimBlockedByCancelException(
                    ancestry.Outcome == ElsaBrainCellBridgeService.AncestryOutcome.CancelRequested ? ancestry.HighestMarkedId : null);
        }

        // Unfinished run whose claimed bookmark is missing from state while receipt data is still present -> deferred.
        if (!bookmarkPresent)
            return new StoredReceiptSettleResult(state, StoredReceiptStatus.Deferred);

        // Claimed bookmark present but not resumable yet -> deferred.
        if (!Tamma.ElsaServer.Endpoints.ResumeGuard.IsResumable(state, claimedBm))
            return new StoredReceiptSettleResult(state, StoredReceiptStatus.Deferred);

        if (pruneOrphans)
        {
            var liveIds = state.Bookmarks.Select(b => b.Id).ToArray();
            if (bookmarks is not null)
            {
                var liveSet = liveIds.ToHashSet(StringComparer.Ordinal);
                var orphanIds = (await bookmarks.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = state.Id }, ct).ConfigureAwait(false))
                    .Where(b => !liveSet.Contains(b.Id))
                    .Select(b => b.Id)
                    .ToList();
                if (orphanIds.Count > 0)
                    await bookmarks.DeleteAsync(new BookmarkFilter { WorkflowInstanceId = state.Id, BookmarkIds = orphanIds }, ct).ConfigureAwait(false);
            }
            else if (lease.Fence is PostgresRunClaimFence pgFence)
            {
                await pgFence.PruneOrphanBookmarksAsync(state.Id, lease.Generation, liveIds, ct).ConfigureAwait(false);
            }
        }

        IDictionary<string, object> parsedInput;
        try
        {
            parsedInput = ClaimInputCodec.Deserialize(storedJson);
        }
        catch (JsonException)
        {
            return new StoredReceiptSettleResult(state, StoredReceiptStatus.Deferred);
        }
        parsedInput[DesktopStepMailbox.InputSettlingStoredReceipt] = "true";

        int[] retryDelaysMs = [50, 150];
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await client.RunInstanceAsync(new RunWorkflowInstanceRequest
                {
                    BookmarkId = claimedBm,
                    Input = parsedInput,
                }, ct).ConfigureAwait(false);
                break;
            }
            catch (Exception ex) when (attempt < retryDelaysMs.Length
                                       && ex is not OperationCanceledException
                                           and not RunClaimLostException
                                           and not StoredClaimBlockedByCancelException
                                           and not BrainRunDeferredException
                                           and not JsonException
                                       && ElsaBrainCellBridgeService.IsStorageTransactionFailure(ex))
            {
                await Task.Delay(retryDelaysMs[attempt], ct).ConfigureAwait(false);
                var recheck = await client.ExportStateAsync(ct).ConfigureAwait(false);
                if (recheck is not null
                    && !recheck.Bookmarks.Any(b => string.Equals(b.Id, claimedBm, StringComparison.Ordinal)))
                {
                    // Only treat the storage exception as an already-committed save if the claim was cleared too;
                    // otherwise rethrow so the caller gets 503 without dropping the claim.
                    if (!await lease.Fence.HasStoredInputAsync(state.Id, ct).ConfigureAwait(false))
                        break;
                    throw;
                }
            }
        }

        var updated = await client.ExportStateAsync(ct).ConfigureAwait(false);
        if (updated is null)
            return new StoredReceiptSettleResult(state, StoredReceiptStatus.Deferred);

        // Proof 1: bookmark is absent from the freshly loaded state ("finished" alone is not proof).
        var bookmarkGone = !updated.Bookmarks.Any(b => string.Equals(b.Id, claimedBm, StringComparison.Ordinal));
        if (!bookmarkGone)
            return new StoredReceiptSettleResult(updated, StoredReceiptStatus.Deferred);

        // Sync due_at and clear receipt data on non-Postgres stores; on Postgres the SaveChangesInterceptor
        // clears it atomically in the state-save transaction.
        if (lease.Fence is not PostgresRunClaimFence)
        {
            await lease.Fence.ClearBookmarkClaimAsync(state.Id, lease.Generation, CancellationToken.None).ConfigureAwait(false);
            await lease.Fence.SyncDueAtAsync(state.Id, lease.Generation, WorkflowDelayDeadline.EarliestDueAt(updated), CancellationToken.None).ConfigureAwait(false);
        }

        // Proof 2: receipt data is cleared in the claim row.
        if (await lease.Fence.HasStoredInputAsync(state.Id, ct).ConfigureAwait(false))
            return new StoredReceiptSettleResult(updated, StoredReceiptStatus.Deferred);

        return new StoredReceiptSettleResult(
            updated,
            StoredReceiptStatus.Done,
            new SettledStoredReceipt(claimedBm, storedJson));
    }
}

/// <summary>
/// EF Core <see cref="SaveChangesInterceptor"/> attached to Elsa's management and runtime
/// DbContexts: wraps every fenced <c>SaveChanges</c> in a PostgreSQL transaction, locks
/// <c>"Elsa"."tamma_brain_run_claims" ... FOR UPDATE</c>, updates <c>due_at</c> from the saved
/// workflow state, and clears consumed pending receipt data in the same transaction.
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

        Dictionary<string, PostgresRunClaimFence.InstanceSaveState>? savedInstances = null;
        foreach (var entry in db.ChangeTracker.Entries<WorkflowInstance>())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
                continue;
            if (entry.State == EntityState.Deleted)
            {
                savedInstances ??= new Dictionary<string, PostgresRunClaimFence.InstanceSaveState>(StringComparer.Ordinal);
                savedInstances[entry.Entity.Id] = new PostgresRunClaimFence.InstanceSaveState(Array.Empty<string>(), null);
            }
            else if (entry.Entity.WorkflowState is { } ws)
            {
                savedInstances ??= new Dictionary<string, PostgresRunClaimFence.InstanceSaveState>(StringComparer.Ordinal);
                var liveBms = ws.Bookmarks?.Select(b => b.Id).ToArray() ?? Array.Empty<string>();
                var dueAt = entry.Entity.Status == WorkflowStatus.Finished ? null : WorkflowDelayDeadline.EarliestDueAt(ws);
                savedInstances[entry.Entity.Id] = new PostgresRunClaimFence.InstanceSaveState(liveBms, dueAt);
            }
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
            await PostgresRunClaimFence.VerifyInTransactionAsync(tx.Connection!, tx, leases, cancellationToken, savedInstances)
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
