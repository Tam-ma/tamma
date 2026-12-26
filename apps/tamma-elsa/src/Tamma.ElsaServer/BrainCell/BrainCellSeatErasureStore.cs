using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>Thrown when a write or reservation is refused because the seat or instance is erased.</summary>
public sealed class SeatErasedException(string message) : InvalidOperationException(message);

/// <summary>Thrown when an existing owner row conflicts with the caller's pool, tenant, seat, parent, or definition.</summary>
public sealed class SeatOwnerConflictException(string message) : InvalidOperationException(message);

/// <summary>Thrown when a seat lock, trigger check, or database operation cannot complete within the request.</summary>
public sealed class SeatBusyException(string message, Exception? inner = null) : TimeoutException(message, inner);

/// <summary>SQLSTATE and exception helpers for database-enforced erased-instance refusals and retryable conflicts.</summary>
public static class SeatErasureErrors
{
    /// <summary>Custom PostgreSQL SQLSTATE raised by <c>tamma_guard_erased_instance()</c>.</summary>
    public const string ErasedSqlState = "P0410";

    /// <summary>Custom PostgreSQL SQLSTATE raised by <c>tamma_guard_owner_delete()</c> when run rows still exist.</summary>
    public const string OwnerHasRowsSqlState = "P0411";

    public static bool IsInstanceErased(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is SeatErasedException) return true;
            if (cur is PostgresException pg && string.Equals(pg.SqlState, ErasedSqlState, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static bool IsOwnerHasRows(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
            if (cur is PostgresException pg && string.Equals(pg.SqlState, OwnerHasRowsSqlState, StringComparison.Ordinal))
                return true;
        return false;
    }

    public static bool IsOwnerConflict(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
            if (cur is SeatOwnerConflictException) return true;
        return false;
    }

    public static bool IsSeatBusy(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
            if (cur is SeatBusyException) return true;
        return false;
    }

    public static bool IsRetryableDbConflict(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
            if (cur is PostgresException pg && pg.SqlState is "40P01" or "40001")
                return true;
        return false;
    }

    public static bool IsDbUnavailable(Exception ex)
    {
        if (IsInstanceErased(ex)) return false;
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is NpgsqlException or System.Net.Sockets.SocketException or IOException)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Positive check that persisted workflow state JSON represents a child in its initial
    /// post-creation state (never executed). Unreadable, null, or unexpected state returns
    /// <c>false</c> so half-started cleanup leaves the row untouched.
    /// </summary>
    internal static bool IsUnstartedInitialChildData(string? data, IReadOnlySet<string> allowedProperties)
    {
        if (string.IsNullOrWhiteSpace(data)) return false;
        try
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            if (TryGetPropertyIgnoreCase(root, "subStatus", out var subStatus))
            {
                var isPending = subStatus.ValueKind switch
                {
                    JsonValueKind.String => string.Equals(subStatus.GetString(), nameof(WorkflowSubStatus.Pending), StringComparison.OrdinalIgnoreCase),
                    JsonValueKind.Number => subStatus.TryGetInt32(out var n) && n == (int)WorkflowSubStatus.Pending,
                    _ => false,
                };
                if (!isPending) return false;
            }

            if (TryGetPropertyIgnoreCase(root, "executionLogSequence", out var seq)
                && (seq.ValueKind != JsonValueKind.Number || !seq.TryGetInt64(out var seqVal) || seqVal != 0))
                return false;

            foreach (var listName in new[] { "activityExecutionContexts", "bookmarks", "incidents" })
            {
                if (TryGetPropertyIgnoreCase(root, listName, out var arr))
                {
                    if (!IsEmptyJsonList(arr))
                        return false;
                }
            }

            if (!TryGetPropertyIgnoreCase(root, "properties", out var props) || props.ValueKind != JsonValueKind.Object)
                return false;

            foreach (var prop in props.EnumerateObject())
            {
                if (prop.Name is "$id" or "$type") continue;
                if (!allowedProperties.Contains(prop.Name))
                    return false;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }

        static bool IsEmptyJsonList(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Null) return true;
            if (element.ValueKind == JsonValueKind.Array) return element.GetArrayLength() == 0;
            if (element.ValueKind == JsonValueKind.Object)
            {
                var foundValues = false;
                foreach (var prop in element.EnumerateObject())
                {
                    if (prop.Name == "$values")
                    {
                        if (prop.Value.ValueKind != JsonValueKind.Array || prop.Value.GetArrayLength() != 0)
                            return false;
                        foundValues = true;
                    }
                    else if (!prop.Name.StartsWith('$'))
                    {
                        return false;
                    }
                }
                return foundValues;
            }
            return false;
        }

        static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
        {
            foreach (var prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
            value = default;
            return false;
        }
    }
}

/// <summary>Derives coordination keys for seat erasure.</summary>
public static class SeatErasureKeys
{
    /// <summary>Constant prefix carried by every Brain workflow instance id.</summary>
    public const string BrainInstanceIdPrefix = "tbr-";

    public static bool IsBrainInstanceId(string? instanceId)
        => instanceId is not null && instanceId.StartsWith(BrainInstanceIdPrefix, StringComparison.Ordinal);

    public static string ComputeSeatHash(string pool, string tenantId, string seatId)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{pool}\0{tenantId}\0{seatId}"))).ToLowerInvariant();

    public static long ComputeAdvisoryLockKey(string pool, string tenantId, string seatId)
        => BinaryPrimitives.ReadInt64LittleEndian(
            SHA256.HashData(Encoding.UTF8.GetBytes($"tamma:seat-erase:{ComputeSeatHash(pool, tenantId, seatId)}")).AsSpan(0, 8));

    public static string SeatMarkKey(string seatHash) => $"seat:{seatHash}";
}

/// <summary>Coordinates run ownership, write checks and cleanup.</summary>
public interface ISeatErasureStore
{
    bool IsReady { get; }
    bool TriggersHealthy { get; }
    string? FailureReason { get; }

    Task EnsureSchemaAsync(CancellationToken ct = default);
    Task WaitUntilReadyAsync(CancellationToken ct = default);
    Task<bool> VerifyTriggersEnabledAsync(CancellationToken ct = default);

    Task ReserveOwnerAsync(
        string instanceId, string rootId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct,
        string? parentId = null);
    Task<string?> TryGetRootIdAsync(string instanceId, CancellationToken ct);
    Task<bool> IsInstanceErasedAsync(string instanceId, CancellationToken ct);
    Task<IReadOnlySet<string>> GetErasedInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct);
    Task CleanupHalfStartedChildAsync(
        string childId, string parentId, string rootId, string expectedDefinitionId,
        string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct, IServiceProvider? services = null);

    Task<bool> IsSeatErasedAsync(string pool, string tenantId, string seatId, CancellationToken ct);
    Task MarkSeatErasedAsync(string pool, string tenantId, string seatId, TimeSpan grace, CancellationToken ct);
    Task AcquireAndReleaseExclusiveSeatBarrierAsync(
        string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct);
    Task<IReadOnlyList<string>> MarkSeatOwnersErasedAndListIdsAsync(
        string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct);
    Task<long> DeleteInstancesByIdsAsync(
        IReadOnlyCollection<string> instanceIds,
        bool deleteOwnerRows,
        CancellationToken ct,
        IServiceProvider? services = null,
        bool preserveErasedOwners = false,
        IList<string>? deletedBookmarkIds = null,
        (string Pool, string TenantId, string SeatId)? seatBarrier = null);
    Task<bool> AnyInstanceRowsExistAsync(
        IReadOnlyCollection<string> instanceIds, CancellationToken ct, IServiceProvider? services = null,
        IReadOnlyCollection<string>? bookmarkIds = null);
    Task<long> CountUnownedBrainRowsAsync(int limit, CancellationToken ct, IServiceProvider? services = null);
    Task ClearErasedOwnerIdentifiersAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct);

    Task<int> RunSecondPassBatchAsync(
        string pool, DateTimeOffset erasedBefore, int limit, CancellationToken ct, IServiceProvider? services = null);
    Task<int> PruneExpiredMarksAsync(CancellationToken ct);
}

/// <summary>In-memory implementation for unit tests without PostgreSQL.</summary>
public sealed class InMemorySeatErasureStore(TimeProvider? time = null) : ISeatErasureStore
{
    public sealed record OwnerRow(
        string InstanceId, string RootId, string Pool, string? TenantId, string? SeatId,
        string SeatHash, DateTimeOffset CreatedAt, DateTimeOffset? ErasedAt);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, OwnerRow> _owners = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _marks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _seatGates = new(StringComparer.Ordinal);
    private readonly object _ownerLock = new();

    private readonly object _readyGate = new();
    private bool _isReady = true;
    private TaskCompletionSource _readyTcs = CompletedTcs();

    private static TaskCompletionSource CompletedTcs()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult();
        return tcs;
    }

    public bool IsReady
    {
        get { lock (_readyGate) return _isReady; }
        set
        {
            lock (_readyGate)
            {
                if (_isReady == value) return;
                _isReady = value;
                if (value) _readyTcs.TrySetResult();
                else _readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    public bool TriggersHealthy { get; set; } = true;
    public string? FailureReason => !IsReady
        ? "seat_erasure_unready"
        : TriggersHealthy ? null : "seat_erasure_triggers_missing";
    public IReadOnlyDictionary<string, OwnerRow> OwnersForTesting => _owners;
    public bool RemoveOwnerForTesting(string instanceId) => _owners.TryRemove(instanceId, out _);

    public Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        IsReady = true;
        return Task.CompletedTask;
    }

    public Task WaitUntilReadyAsync(CancellationToken ct = default)
    {
        Task wait;
        lock (_readyGate)
        {
            if (_isReady) return Task.CompletedTask;
            wait = _readyTcs.Task;
        }
        return wait.WaitAsync(ct);
    }

    public Task<bool> VerifyTriggersEnabledAsync(CancellationToken ct = default) => Task.FromResult(IsReady && TriggersHealthy);

    private void EnsureReadyForRequest()
    {
        if (!IsReady || !TriggersHealthy)
            throw new SeatBusyException(FailureReason ?? "Seat erasure store is not ready.");
    }

    private SemaphoreSlim GateFor(string seatHash) => _seatGates.GetOrAdd(seatHash, static _ => new SemaphoreSlim(1, 1));

    private bool IsMarkActive(string seatHash)
    {
        var key = SeatErasureKeys.SeatMarkKey(seatHash);
        if (!_marks.TryGetValue(key, out var expiresAt)) return false;
        if (expiresAt > _time.GetUtcNow()) return true;
        _marks.TryRemove(key, out _);
        return false;
    }

    public async Task ReserveOwnerAsync(
        string instanceId, string rootId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct,
        string? parentId = null)
    {
        if (string.IsNullOrWhiteSpace(instanceId) || string.IsNullOrWhiteSpace(rootId)
            || string.IsNullOrWhiteSpace(pool) || string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(seatId))
            throw new SeatOwnerConflictException("Ownership identifiers must be non-empty.");
        EnsureReadyForRequest();

        var hash = SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId);
        var gate = GateFor(hash);
        if (!await gate.WaitAsync(timeout, ct).ConfigureAwait(false))
            throw new SeatBusyException("Timed out waiting for seat lock.");
        try
        {
            if (IsMarkActive(hash))
                throw new SeatErasedException("Seat erasure mark is active.");

            var isChild = !string.Equals(instanceId, rootId, StringComparison.Ordinal) || !string.IsNullOrWhiteSpace(parentId);
            lock (_ownerLock)
            {
                if (isChild)
                {
                    var ancestors = new HashSet<string>(StringComparer.Ordinal) { rootId };
                    if (!string.IsNullOrWhiteSpace(parentId)) ancestors.Add(parentId);
                    foreach (var ancestorId in ancestors.OrderBy(x => x, StringComparer.Ordinal))
                    {
                        if (!_owners.TryGetValue(ancestorId, out var anc))
                            throw new SeatOwnerConflictException("Parent or root owner row is missing.");
                        if (anc.ErasedAt is not null)
                            throw new SeatErasedException("Parent or root owner row is erased.");
                        if (!string.Equals(anc.Pool, pool, StringComparison.Ordinal)
                            || !string.Equals(anc.TenantId, tenantId, StringComparison.Ordinal)
                            || !string.Equals(anc.SeatId, seatId, StringComparison.Ordinal))
                            throw new SeatOwnerConflictException("Parent or root owner row does not match caller.");
                    }
                }

                if (_owners.TryGetValue(instanceId, out var existing))
                {
                    if (existing.ErasedAt is not null)
                        throw new SeatErasedException("Instance owner row is erased.");
                    if (!string.Equals(existing.Pool, pool, StringComparison.Ordinal)
                        || !string.Equals(existing.TenantId, tenantId, StringComparison.Ordinal)
                        || !string.Equals(existing.SeatId, seatId, StringComparison.Ordinal)
                        || !string.Equals(existing.RootId, rootId, StringComparison.Ordinal))
                        throw new SeatOwnerConflictException("Existing owner row does not match caller.");
                }
                else
                {
                    _owners[instanceId] = new OwnerRow(instanceId, rootId, pool, tenantId, seatId, hash, _time.GetUtcNow(), null);
                }
            }
        }
        finally { gate.Release(); }
    }

    public Task<string?> TryGetRootIdAsync(string instanceId, CancellationToken ct)
    {
        EnsureReadyForRequest();
        return Task.FromResult(_owners.TryGetValue(instanceId, out var row) ? row.RootId : null);
    }

    public Task<bool> IsInstanceErasedAsync(string instanceId, CancellationToken ct)
    {
        EnsureReadyForRequest();
        return Task.FromResult(_owners.TryGetValue(instanceId, out var row) && row.ErasedAt is not null);
    }

    public Task<IReadOnlySet<string>> GetErasedInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
    {
        EnsureReadyForRequest();
        var erased = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in instanceIds)
            if (_owners.TryGetValue(id, out var row) && row.ErasedAt is not null)
                erased.Add(id);
        return Task.FromResult<IReadOnlySet<string>>(erased);
    }

    public async Task CleanupHalfStartedChildAsync(
        string childId, string parentId, string rootId, string expectedDefinitionId,
        string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct, IServiceProvider? services = null)
    {
        if (string.IsNullOrWhiteSpace(childId) || string.IsNullOrWhiteSpace(parentId) || string.IsNullOrWhiteSpace(rootId)
            || string.IsNullOrWhiteSpace(expectedDefinitionId) || string.IsNullOrWhiteSpace(pool)
            || string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(seatId))
            throw new SeatOwnerConflictException("Child cleanup identifiers must be non-empty.");
        EnsureReadyForRequest();

        if (services?.GetService<IRunClaimFence>() is InMemoryRunClaimFence memFence)
        {
            foreach (var lease in WorkflowRunClaimContext.CurrentLeases)
                if (!await memFence.IsCurrentAsync(lease.InstanceId, lease.Generation, ct).ConfigureAwait(false))
                    throw new RunClaimLostException(lease.InstanceId, lease.Generation, -1);
            var pending = await memFence.FindPendingClaimIdsAsync(new[] { childId }, ct).ConfigureAwait(false);
            if (pending.Contains(childId))
                throw new SeatOwnerConflictException("Child instance has a pending bookmark claim.");
        }

        if (services?.GetService<IWorkflowInstanceStore>() is { } instStore)
        {
            var inst = await instStore.FindAsync(new WorkflowInstanceFilter { Id = childId }, ct).ConfigureAwait(false);
            if (inst is not null)
            {
                if (!string.Equals(inst.ParentWorkflowInstanceId, parentId, StringComparison.Ordinal)
                    || !string.Equals(inst.DefinitionId, expectedDefinitionId, StringComparison.Ordinal))
                    throw new SeatOwnerConflictException("Child instance parent or definition does not match.");
                if (inst.Status != WorkflowStatus.Running
                    || inst.SubStatus != WorkflowSubStatus.Pending
                    || inst.WorkflowState is not { } st
                    || st.SubStatus != WorkflowSubStatus.Pending
                    || st.ExecutionLogSequence > 0
                    || st.Incidents.Count > 0
                    || st.Properties is null
                    || st.ActivityExecutionContexts.Count > 0
                    || st.Bookmarks.Count > 0
                    || !st.Properties.Keys.All(ElsaBrainCellBridgeService.InitialChildProperties.Contains))
                    throw new SeatOwnerConflictException("Child instance is not in its unstarted initial state.");
            }
        }

        if (services?.GetService<IBookmarkStore>() is { } bmStore)
        {
            var bms = await bmStore.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = childId }, ct).ConfigureAwait(false);
            if (bms.Any())
                throw new SeatOwnerConflictException("Child instance already has bookmarks.");
        }

        lock (_ownerLock)
        {
            if (!_owners.TryGetValue(childId, out var owner))
                throw new SeatOwnerConflictException("Child instance has no active owner row.");
            if (owner.ErasedAt is not null)
                throw new SeatErasedException("Child instance owner is erased.");
            if (!string.Equals(owner.RootId, rootId, StringComparison.Ordinal)
                || !string.Equals(owner.Pool, pool, StringComparison.Ordinal)
                || !string.Equals(owner.TenantId, tenantId, StringComparison.Ordinal)
                || !string.Equals(owner.SeatId, seatId, StringComparison.Ordinal))
                throw new SeatOwnerConflictException("Child instance owner does not match.");
        }

        await DeleteInstancesByIdsAsync(new[] { childId }, deleteOwnerRows: false, ct, services).ConfigureAwait(false);
    }

    public Task<bool> IsSeatErasedAsync(string pool, string tenantId, string seatId, CancellationToken ct)
    {
        EnsureReadyForRequest();
        return Task.FromResult(IsMarkActive(SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId)));
    }

    public Task MarkSeatErasedAsync(string pool, string tenantId, string seatId, TimeSpan grace, CancellationToken ct)
    {
        EnsureReadyForRequest();
        var key = SeatErasureKeys.SeatMarkKey(SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId));
        var next = _time.GetUtcNow() + grace;
        _marks.AddOrUpdate(key, next, (_, cur) => cur > next ? cur : next);
        return Task.CompletedTask;
    }

    public async Task AcquireAndReleaseExclusiveSeatBarrierAsync(
        string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct)
    {
        EnsureReadyForRequest();
        var gate = GateFor(SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId));
        if (!await gate.WaitAsync(timeout, ct).ConfigureAwait(false))
            throw new SeatBusyException("Timed out waiting for exclusive seat barrier.");
        gate.Release();
    }

    public Task<IReadOnlyList<string>> MarkSeatOwnersErasedAndListIdsAsync(
        string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct)
    {
        EnsureReadyForRequest();
        var hash = SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId);
        var now = _time.GetUtcNow();
        var ids = new List<string>();
        lock (_ownerLock)
        {
            foreach (var row in _owners.Values
                .Where(o => string.Equals(o.SeatHash, hash, StringComparison.Ordinal))
                .OrderBy(o => o.InstanceId, StringComparer.Ordinal)
                .ToList())
            {
                _owners[row.InstanceId] = row with { ErasedAt = now };
                ids.Add(row.InstanceId);
            }
        }
        return Task.FromResult<IReadOnlyList<string>>(ids);
    }

    public async Task<long> DeleteInstancesByIdsAsync(
        IReadOnlyCollection<string> instanceIds, bool deleteOwnerRows,
        CancellationToken ct, IServiceProvider? services = null,
        bool preserveErasedOwners = false, IList<string>? deletedBookmarkIds = null,
        (string Pool, string TenantId, string SeatId)? seatBarrier = null)
    {
        if (instanceIds.Count == 0) return 0;
        EnsureReadyForRequest();
        var ids = instanceIds.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();

        SemaphoreSlim? gate = null;
        if (seatBarrier is { } sb && !string.IsNullOrWhiteSpace(sb.Pool)
            && !string.IsNullOrWhiteSpace(sb.TenantId) && !string.IsNullOrWhiteSpace(sb.SeatId))
        {
            var hash = SeatErasureKeys.ComputeSeatHash(sb.Pool, sb.TenantId, sb.SeatId);
            gate = GateFor(hash);
            if (!await gate.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
                throw new SeatBusyException("Timed out waiting for seat barrier.");
            if (IsMarkActive(hash))
            {
                gate.Release();
                throw new SeatErasedException("Seat erasure mark is active; leaving run to seat eraser.");
            }
        }

        try
        {
            if (services?.GetService<IRunClaimFence>() is InMemoryRunClaimFence memFence)
            {
                foreach (var lease in WorkflowRunClaimContext.CurrentLeases)
                    if (!await memFence.IsCurrentAsync(lease.InstanceId, lease.Generation, ct).ConfigureAwait(false))
                        throw new RunClaimLostException(lease.InstanceId, lease.Generation, -1);
            }

            if (deleteOwnerRows && preserveErasedOwners)
            {
                lock (_ownerLock)
                {
                    foreach (var id in ids)
                        if (_owners.TryGetValue(id, out var row) && row.ErasedAt is not null)
                            throw new SeatErasedException("Instance owner row is erased; leaving run to seat eraser.");
                }
            }

            long deleted = 0;
            if (services is not null)
            {
                var bmIds = new List<string>();
                if (services.GetService<IBookmarkStore>() is { } bmStore)
                {
                    var foundBms = await bmStore.FindManyAsync(new BookmarkFilter { WorkflowInstanceIds = ids }, ct).ConfigureAwait(false);
                    foreach (var b in foundBms)
                    {
                        bmIds.Add(b.Id);
                        deletedBookmarkIds?.Add(b.Id);
                    }
                }
                if (services.GetService<IBookmarkQueueStore>() is { } q)
                {
                    foreach (var id in ids)
                        await q.DeleteAsync(new BookmarkQueueFilter { WorkflowInstanceId = id }, ct).ConfigureAwait(false);
                    foreach (var bmId in bmIds)
                        await q.DeleteAsync(new BookmarkQueueFilter { BookmarkId = bmId }, ct).ConfigureAwait(false);
                }
                if (services.GetService<IBookmarkStore>() is { } bm)
                    await bm.DeleteAsync(new BookmarkFilter { WorkflowInstanceIds = ids }, ct).ConfigureAwait(false);
                if (services.GetService<IActivityExecutionStore>() is { } act)
                    await act.DeleteManyAsync(new ActivityExecutionRecordFilter { WorkflowInstanceIds = ids }, ct).ConfigureAwait(false);
                if (services.GetService<IWorkflowExecutionLogStore>() is { } log)
                    await log.DeleteManyAsync(new WorkflowExecutionLogRecordFilter { WorkflowInstanceIds = ids }, ct).ConfigureAwait(false);
                if (services.GetService<IWorkflowInstanceManager>() is { } mgr)
                    deleted = await mgr.BulkDeleteAsync(new WorkflowInstanceFilter { Ids = ids }, ct).ConfigureAwait(false);
                else if (services.GetService<IWorkflowInstanceStore>() is { } inst)
                    deleted = await inst.DeleteAsync(new WorkflowInstanceFilter { Ids = ids }, ct).ConfigureAwait(false);

                if (services.GetService<IRunClaimFence>() is InMemoryRunClaimFence fence)
                    fence.RemoveClaimsForTesting(ids);
            }

            if (deleteOwnerRows)
            {
                lock (_ownerLock)
                {
                    foreach (var id in ids)
                    {
                        if (preserveErasedOwners && _owners.TryGetValue(id, out var row) && row.ErasedAt is not null)
                            continue;
                        _owners.TryRemove(id, out _);
                    }
                }
            }

            return deleted;
        }
        finally
        {
            gate?.Release();
        }
    }

    public async Task<bool> AnyInstanceRowsExistAsync(
        IReadOnlyCollection<string> instanceIds, CancellationToken ct, IServiceProvider? services = null,
        IReadOnlyCollection<string>? bookmarkIds = null)
    {
        EnsureReadyForRequest();
        if (instanceIds.Count == 0 || services is null) return false;
        var ids = instanceIds.ToList();
        if (services.GetService<IWorkflowInstanceStore>() is { } inst
            && (await inst.SummarizeManyAsync(new WorkflowInstanceFilter { Ids = ids }, ct).ConfigureAwait(false)).Any())
            return true;
        if (services.GetService<IBookmarkStore>() is { } bm
            && (await bm.FindManyAsync(new BookmarkFilter { WorkflowInstanceIds = ids }, ct).ConfigureAwait(false)).Any())
            return true;
        if (services.GetService<IRunClaimFence>() is InMemoryRunClaimFence fence
            && ids.Any(fence.Contains))
            return true;
        return false;
    }

    public async Task<long> CountUnownedBrainRowsAsync(int limit, CancellationToken ct, IServiceProvider? services = null)
    {
        EnsureReadyForRequest();
        if (services is null || limit <= 0) return 0;
        long count = 0;
        if (services.GetService<IWorkflowInstanceStore>() is { } instStore)
        {
            var summaries = await instStore.SummarizeManyAsync(new WorkflowInstanceFilter(), ct).ConfigureAwait(false);
            foreach (var s in summaries)
            {
                if (SeatErasureKeys.IsBrainInstanceId(s.Id) && !_owners.ContainsKey(s.Id))
                {
                    count++;
                    if (count >= limit) return count;
                }
            }
        }
        if (services.GetService<IRunClaimFence>() is InMemoryRunClaimFence fence)
        {
            foreach (var id in fence.ClaimIdsForTesting)
            {
                if (SeatErasureKeys.IsBrainInstanceId(id) && !_owners.ContainsKey(id))
                {
                    count++;
                    if (count >= limit) return count;
                }
            }
        }
        return count;
    }

    public Task ClearErasedOwnerIdentifiersAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
    {
        EnsureReadyForRequest();
        lock (_ownerLock)
        {
            foreach (var id in instanceIds)
                if (_owners.TryGetValue(id, out var row))
                    _owners[id] = row with { TenantId = null, SeatId = null };
        }
        return Task.CompletedTask;
    }

    public async Task<int> RunSecondPassBatchAsync(
        string pool, DateTimeOffset erasedBefore, int limit, CancellationToken ct, IServiceProvider? services = null)
    {
        EnsureReadyForRequest();
        List<string> ids;
        lock (_ownerLock)
        {
            ids = _owners.Values
                .Where(o => string.Equals(o.Pool, pool, StringComparison.Ordinal)
                            && o.ErasedAt is { } ea && ea <= erasedBefore)
                .OrderBy(o => o.InstanceId, StringComparer.Ordinal)
                .Take(limit)
                .Select(o => o.InstanceId)
                .ToList();
        }
        if (ids.Count == 0) return 0;

        await DeleteInstancesByIdsAsync(ids, deleteOwnerRows: true, ct, services).ConfigureAwait(false);
        return ids.Count;
    }

    public Task<int> PruneExpiredMarksAsync(CancellationToken ct)
    {
        EnsureReadyForRequest();
        var now = _time.GetUtcNow();
        var pruned = 0;
        foreach (var (key, exp) in _marks.ToArray())
            if (exp <= now && _marks.TryRemove(key, out _)) pruned++;
        return Task.FromResult(pruned);
    }
}

/// <summary>
/// PostgreSQL implementation of seat-erasure coordination and write guards.
/// Multi-table transactions acquire row locks in the order
/// <c>claims -&gt; instances -&gt; bookmarks -&gt; owners</c>.
/// </summary>
public sealed class PostgresSeatErasureStore : ISeatErasureStore
{
    public const string DefaultSchema = "Elsa";
    public const string ErasuresTableName = "tamma_brain_seat_erasures";
    public const string OwnersTableName = "tamma_brain_run_owners";
    public const string GuardFunctionName = "tamma_guard_erased_instance";
    public const string GuardTriggerName = "trg_tamma_guard_erased_instance";
    public const string OwnerDeleteGuardFunctionName = "tamma_guard_owner_delete";
    public const string OwnerDeleteGuardTriggerName = "trg_tamma_guard_owner_delete";
    public const string GuardFunctionVersionMarker = "tamma_guard_version=5";
    private static readonly string GuardFunctionVersionRegex =
        $@"(^|\r?\n)[ \t]*--[ \t]*{Regex.Escape(GuardFunctionVersionMarker)}[ \t]*(\r?\n|$)";
    public const string SchemaLockName = "tamma:seat-erasure:schema";

    private const int StartupDdlLockTimeoutMs = 5_000;

    public static readonly IReadOnlyList<string> GuardedTables = new[]
    {
        "WorkflowInstances",
        "Bookmarks",
        "BookmarkQueueItems",
        "WorkflowInboxMessages",
        "ActivityExecutionRecords",
        "WorkflowExecutionLogRecords",
        PostgresRunClaimFence.TableName,
    };

    private static readonly Regex SafeIdentifier = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    private readonly string _connectionString;
    private readonly string _schema;
    private readonly string _erasuresTable, _ownersTable, _instancesTable, _bookmarksTable;
    private readonly string _bookmarkQueueItemsTable, _inboxMessagesTable, _activityRecordsTable, _executionLogsTable, _claimsTable;
    private readonly TimeProvider _time;
    private readonly ILogger<PostgresSeatErasureStore>? _logger;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private readonly TaskCompletionSource _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _initialized;
    private volatile bool _triggersHealthy;
    private volatile string? _failureReason;

    public PostgresSeatErasureStore(
        string connectionString,
        string schema = DefaultSchema,
        TimeProvider? time = null,
        ILogger<PostgresSeatErasureStore>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("Connection string is required.", nameof(connectionString));
        if (string.IsNullOrWhiteSpace(schema) || !SafeIdentifier.IsMatch(schema))
            throw new ArgumentException("Schema must be a valid SQL identifier.", nameof(schema));

        _connectionString = connectionString;
        _schema = schema;
        _erasuresTable = $"\"{schema}\".\"{ErasuresTableName}\"";
        _ownersTable = $"\"{schema}\".\"{OwnersTableName}\"";
        _instancesTable = $"\"{schema}\".\"WorkflowInstances\"";
        _bookmarksTable = $"\"{schema}\".\"Bookmarks\"";
        _bookmarkQueueItemsTable = $"\"{schema}\".\"BookmarkQueueItems\"";
        _inboxMessagesTable = $"\"{schema}\".\"WorkflowInboxMessages\"";
        _activityRecordsTable = $"\"{schema}\".\"ActivityExecutionRecords\"";
        _executionLogsTable = $"\"{schema}\".\"WorkflowExecutionLogRecords\"";
        _claimsTable = $"\"{schema}\".\"{PostgresRunClaimFence.TableName}\"";
        _time = time ?? TimeProvider.System;
        _logger = logger;
    }

    public string Schema => _schema;
    public bool IsReady => _initialized;
    public bool TriggersHealthy => _triggersHealthy;
    public string? FailureReason => _failureReason;

    public Task WaitUntilReadyAsync(CancellationToken ct = default)
        => _initialized ? Task.CompletedTask : _readyTcs.Task.WaitAsync(ct);

    internal void MarkInitializedForTesting()
    {
        _initialized = true;
        _triggersHealthy = true;
        _failureReason = null;
        _readyTcs.TrySetResult();
    }

    /// <summary>
    /// Startup-only setup: ensures tables, versioned guard function, and all 7 triggers exist and
    /// are enabled (re-enabling a disabled trigger with a warning, under a bounded lock timeout).
    /// Request-path methods never call this; they check readiness and fail closed with 503.
    /// </summary>
    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        if (_initialized && _triggersHealthy) return;
        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized && _triggersHealthy) return;
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);

            if (await TablesReadyAsync(conn, ct).ConfigureAwait(false)
                && await CheckGuardsReadyOnConnAsync(conn, null, ct).ConfigureAwait(false))
            {
                await VerifyWriteAccessAsync(conn, ct).ConfigureAwait(false);
                _triggersHealthy = true;
                _failureReason = null;
                _initialized = true;
                _readyTcs.TrySetResult();
                return;
            }

            var lockKey = PostgresAdvisoryDistributedLockProvider.ComputeAdvisoryKey($"{SchemaLockName}:{_schema}");
            await ExecAsync(conn, null, $"SET lock_timeout = '{StartupDdlLockTimeoutMs}ms'; SELECT pg_advisory_lock(@k);", ct, ("k", lockKey))
                .ConfigureAwait(false);
            try
            {
                if (await ScalarAsync(conn, null,
                    "SELECT EXISTS (SELECT 1 FROM information_schema.schemata WHERE schema_name = @s);", ct, ("s", _schema))
                    .ConfigureAwait(false) is not true)
                    await ExecAsync(conn, null, $"CREATE SCHEMA \"{_schema}\";", ct).ConfigureAwait(false);

                await ExecAsync(conn, null, $"""
                    CREATE TABLE IF NOT EXISTS {_erasuresTable} (
                        entry_key   TEXT PRIMARY KEY,
                        expires_at  TIMESTAMPTZ NOT NULL,
                        updated_at  TIMESTAMPTZ NOT NULL DEFAULT NOW()
                    );
                    CREATE INDEX IF NOT EXISTS idx_{ErasuresTableName}_expires_at ON {_erasuresTable} (expires_at);

                    CREATE TABLE IF NOT EXISTS {_ownersTable} (
                        instance_id TEXT PRIMARY KEY,
                        root_id     TEXT NOT NULL,
                        pool        TEXT NOT NULL,
                        tenant_id   TEXT,
                        seat_id     TEXT,
                        seat_hash   TEXT NOT NULL,
                        created_at  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                        erased_at   TIMESTAMPTZ
                    );
                    CREATE INDEX IF NOT EXISTS idx_{OwnersTableName}_seat_hash ON {_ownersTable} (seat_hash);
                    CREATE INDEX IF NOT EXISTS idx_{OwnersTableName}_pool_erased_at ON {_ownersTable} (pool, erased_at) WHERE erased_at IS NOT NULL;
                    """, ct).ConfigureAwait(false);

                await InstallGuardTriggersAsync(conn, ct).ConfigureAwait(false);

                if (!await CheckGuardsReadyOnConnAsync(conn, null, ct).ConfigureAwait(false))
                {
                    _triggersHealthy = false;
                    _initialized = false;
                    _failureReason = "seat_erasure_triggers_missing";
                    throw new InvalidOperationException("One or more seat-erasure database triggers are missing or disabled.");
                }

                await VerifyWriteAccessAsync(conn, ct).ConfigureAwait(false);
                _triggersHealthy = true;
                _failureReason = null;
                _initialized = true;
                _readyTcs.TrySetResult();
            }
            finally
            {
                try
                {
                    if (conn.State == ConnectionState.Open)
                        await ExecAsync(conn, null, "RESET lock_timeout; SELECT pg_advisory_unlock(@k);", CancellationToken.None, ("k", lockKey))
                            .ConfigureAwait(false);
                }
                catch { }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _failureReason ??= "seat_erasure_store_failed";
            throw;
        }
        finally { _initGate.Release(); }
    }

    private async Task InstallGuardTriggersAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        await ExecAsync(conn, null, $"""
            CREATE OR REPLACE FUNCTION "{_schema}".{GuardFunctionName}()
            RETURNS trigger AS $$
            -- {GuardFunctionVersionMarker}
            DECLARE
                v_id text;
                v_erased_at timestamptz;
            BEGIN
                IF TG_TABLE_NAME = 'WorkflowInstances' THEN
                    v_id := NEW."Id";
                ELSIF TG_TABLE_NAME = '{PostgresRunClaimFence.TableName}' THEN
                    v_id := NEW.instance_id;
                ELSIF TG_TABLE_NAME = 'BookmarkQueueItems' THEN
                    v_id := NEW."WorkflowInstanceId";
                    IF (v_id IS NULL OR v_id = '') AND NEW."BookmarkId" IS NOT NULL AND NEW."BookmarkId" <> '' THEN
                        SELECT b."WorkflowInstanceId" INTO v_id
                        FROM "{_schema}"."Bookmarks" b
                        WHERE b."Id" = NEW."BookmarkId"
                        FOR SHARE;
                        -- A queue item that names only a bookmark id whose bookmark is already gone
                        -- is let through: no Brain path enqueues bookmark-only items, and Elsa's own
                        -- bookmark-queue purge removes unmatched items after about a minute.
                        IF NOT FOUND OR v_id IS NULL OR v_id = '' OR LEFT(v_id, {SeatErasureKeys.BrainInstanceIdPrefix.Length}) <> '{SeatErasureKeys.BrainInstanceIdPrefix}' THEN
                            RETURN NEW;
                        END IF;
                        NEW."WorkflowInstanceId" := v_id;
                    END IF;
                ELSE
                    v_id := NEW."WorkflowInstanceId";
                END IF;

                IF v_id IS NULL OR v_id = '' OR LEFT(v_id, {SeatErasureKeys.BrainInstanceIdPrefix.Length}) <> '{SeatErasureKeys.BrainInstanceIdPrefix}' THEN
                    RETURN NEW;
                END IF;

                SELECT o.erased_at INTO v_erased_at
                FROM "{_schema}"."{OwnersTableName}" o
                WHERE o.instance_id = v_id
                FOR SHARE;

                IF NOT FOUND OR v_erased_at IS NOT NULL THEN
                    RAISE EXCEPTION 'tamma_instance_erased' USING ERRCODE = '{SeatErasureErrors.ErasedSqlState}';
                END IF;

                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;

            CREATE OR REPLACE FUNCTION "{_schema}".{OwnerDeleteGuardFunctionName}()
            RETURNS trigger AS $$
            -- {GuardFunctionVersionMarker}
            BEGIN
                IF EXISTS (SELECT 1 FROM "{_schema}"."WorkflowInstances" WHERE "Id" = OLD.instance_id)
                   OR EXISTS (SELECT 1 FROM "{_schema}"."Bookmarks" WHERE "WorkflowInstanceId" = OLD.instance_id)
                   OR EXISTS (SELECT 1 FROM "{_schema}"."BookmarkQueueItems" WHERE "WorkflowInstanceId" = OLD.instance_id)
                   OR EXISTS (SELECT 1 FROM "{_schema}"."WorkflowInboxMessages" WHERE "WorkflowInstanceId" = OLD.instance_id)
                   OR EXISTS (SELECT 1 FROM "{_schema}"."ActivityExecutionRecords" WHERE "WorkflowInstanceId" = OLD.instance_id)
                   OR EXISTS (SELECT 1 FROM "{_schema}"."WorkflowExecutionLogRecords" WHERE "WorkflowInstanceId" = OLD.instance_id)
                   OR EXISTS (SELECT 1 FROM "{_schema}"."{PostgresRunClaimFence.TableName}" WHERE instance_id = OLD.instance_id)
                THEN
                    RAISE EXCEPTION 'tamma_owner_has_rows' USING ERRCODE = '{SeatErasureErrors.OwnerHasRowsSqlState}';
                END IF;
                RETURN OLD;
            END;
            $$ LANGUAGE plpgsql;
            """, ct).ConfigureAwait(false);

        foreach (var table in GuardedTables)
        {
            var tableExists = await ScalarAsync(conn, null, """
                SELECT EXISTS (
                    SELECT 1 FROM information_schema.tables
                    WHERE table_schema = @s AND table_name = @t
                );
                """, ct, ("s", _schema), ("t", table)).ConfigureAwait(false) is true;
            if (!tableExists) continue;

            if (string.Equals(table, "WorkflowInstances", StringComparison.Ordinal))
            {
                await ExecAsync(conn, null, $"""
                    CREATE INDEX IF NOT EXISTS idx_tamma_wi_id_tpo
                        ON {_instancesTable} ("Id" text_pattern_ops);
                    """, ct).ConfigureAwait(false);
            }
            else if (string.Equals(table, PostgresRunClaimFence.TableName, StringComparison.Ordinal))
            {
                await ExecAsync(conn, null, $"""
                    CREATE INDEX IF NOT EXISTS idx_tamma_claims_id_tpo
                        ON {_claimsTable} (instance_id text_pattern_ops);
                    """, ct).ConfigureAwait(false);
            }

            string? enabledState = null;
            var matchesSpec = false;
            await using (var cmd = BuildCmd(conn, null, """
                SELECT t.tgenabled::text,
                       ((t.tgtype & 23) = 23 AND (t.tgtype & 64) = 0
                        AND t.tgqual IS NULL
                        AND COALESCE(cardinality(t.tgattr::int2[]), 0) = 0
                        AND pn.nspname = @s AND p.proname = @fn AND p.pronargs = 0) AS matches_spec
                FROM pg_trigger t
                INNER JOIN pg_class c ON c.oid = t.tgrelid
                INNER JOIN pg_namespace n ON n.oid = c.relnamespace
                INNER JOIN pg_proc p ON p.oid = t.tgfoid
                INNER JOIN pg_namespace pn ON pn.oid = p.pronamespace
                WHERE n.nspname = @s AND c.relname = @t AND t.tgname = @trg AND NOT t.tgisinternal
                LIMIT 1;
                """, ("s", _schema), ("t", table), ("trg", GuardTriggerName), ("fn", GuardFunctionName)))
            await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                if (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    enabledState = r.GetString(0);
                    matchesSpec = r.GetBoolean(1);
                }
            }

            if (enabledState is null)
            {
                await ExecAsync(conn, null, $"""
                    CREATE TRIGGER {GuardTriggerName}
                    BEFORE INSERT OR UPDATE ON "{_schema}"."{table}"
                    FOR EACH ROW EXECUTE FUNCTION "{_schema}".{GuardFunctionName}();
                    """, ct).ConfigureAwait(false);
            }
            else if (!matchesSpec)
            {
                _logger?.LogWarning(
                    "Seat erasure trigger on {Table} did not match expected definition; recreating at startup.",
                    table);
                await ExecAsync(conn, null, $"""
                    DROP TRIGGER {GuardTriggerName} ON "{_schema}"."{table}";
                    CREATE TRIGGER {GuardTriggerName}
                    BEFORE INSERT OR UPDATE ON "{_schema}"."{table}"
                    FOR EACH ROW EXECUTE FUNCTION "{_schema}".{GuardFunctionName}();
                    """, ct).ConfigureAwait(false);
            }
            else if (enabledState is not ("O" or "A"))
            {
                _logger?.LogWarning(
                    "Seat erasure trigger on {Table} was disabled (state={State}); re-enabling at startup.",
                    table, enabledState);
                await ExecAsync(conn, null, $"""
                    ALTER TABLE "{_schema}"."{table}" ENABLE TRIGGER {GuardTriggerName};
                    """, ct).ConfigureAwait(false);
            }
        }

        // Install/verify the BEFORE DELETE guard on tamma_brain_run_owners.
        {
            string? enabledState = null;
            var matchesSpec = false;
            await using (var cmd = BuildCmd(conn, null, """
                SELECT t.tgenabled::text,
                       ((t.tgtype & 11) = 11 AND (t.tgtype & 64) = 0
                        AND t.tgqual IS NULL
                        AND COALESCE(cardinality(t.tgattr::int2[]), 0) = 0
                        AND pn.nspname = @s AND p.proname = @fn AND p.pronargs = 0) AS matches_spec
                FROM pg_trigger t
                INNER JOIN pg_class c ON c.oid = t.tgrelid
                INNER JOIN pg_namespace n ON n.oid = c.relnamespace
                INNER JOIN pg_proc p ON p.oid = t.tgfoid
                INNER JOIN pg_namespace pn ON pn.oid = p.pronamespace
                WHERE n.nspname = @s AND c.relname = @t AND t.tgname = @trg AND NOT t.tgisinternal
                LIMIT 1;
                """, ("s", _schema), ("t", OwnersTableName), ("trg", OwnerDeleteGuardTriggerName), ("fn", OwnerDeleteGuardFunctionName)))
            await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                if (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    enabledState = r.GetString(0);
                    matchesSpec = r.GetBoolean(1);
                }
            }

            if (enabledState is null)
            {
                await ExecAsync(conn, null, $"""
                    CREATE TRIGGER {OwnerDeleteGuardTriggerName}
                    BEFORE DELETE ON {_ownersTable}
                    FOR EACH ROW EXECUTE FUNCTION "{_schema}".{OwnerDeleteGuardFunctionName}();
                    """, ct).ConfigureAwait(false);
            }
            else if (!matchesSpec)
            {
                _logger?.LogWarning(
                    "Seat erasure trigger on {Table} did not match expected definition; recreating at startup.",
                    OwnersTableName);
                await ExecAsync(conn, null, $"""
                    DROP TRIGGER {OwnerDeleteGuardTriggerName} ON {_ownersTable};
                    CREATE TRIGGER {OwnerDeleteGuardTriggerName}
                    BEFORE DELETE ON {_ownersTable}
                    FOR EACH ROW EXECUTE FUNCTION "{_schema}".{OwnerDeleteGuardFunctionName}();
                    """, ct).ConfigureAwait(false);
            }
            else if (enabledState is not ("O" or "A"))
            {
                _logger?.LogWarning(
                    "Seat erasure trigger on {Table} was disabled (state={State}); re-enabling at startup.",
                    OwnersTableName, enabledState);
                await ExecAsync(conn, null, $"""
                    ALTER TABLE {_ownersTable} ENABLE TRIGGER {OwnerDeleteGuardTriggerName};
                    """, ct).ConfigureAwait(false);
            }
        }
    }

    public async Task<bool> VerifyTriggersEnabledAsync(CancellationToken ct = default)
    {
        try
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);
            var ok = await TablesReadyAsync(conn, ct).ConfigureAwait(false)
                && await CheckGuardsReadyOnConnAsync(conn, null, ct).ConfigureAwait(false);
            await SetTriggerHealthAsync(ok, ok ? null : "seat_erasure_triggers_missing", ct).ConfigureAwait(false);
            return ok;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or System.Net.Sockets.SocketException or IOException or OperationCanceledException)
        {
            // Leave _triggersHealthy unchanged on a transient connection error or timeout:
            // healthy cells keep serving once the blip clears, and uninitialized cells remain not-ready.
            return false;
        }
    }

    private async Task SetTriggerHealthAsync(bool ok, string? reason, CancellationToken ct)
    {
        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _triggersHealthy = ok;
            _failureReason = ok ? null : (reason ?? "seat_erasure_triggers_missing");
        }
        finally { _initGate.Release(); }
    }

    /// <summary>
    /// Single readiness predicate used by startup, start reservations, erasure, and health checks:
    /// verifies in one query that every guarded table has an enabled <c>BEFORE INSERT OR UPDATE</c>
    /// <c>FOR EACH ROW</c> write-guard trigger and <c>tamma_brain_run_owners</c> has an enabled
    /// <c>BEFORE DELETE</c> <c>FOR EACH ROW</c> delete-guard trigger (no <c>WHEN</c> condition, no
    /// column list), both bound to this schema's current versioned guard functions.
    /// </summary>
    private async Task<bool> CheckGuardsReadyOnConnAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, CancellationToken ct)
        => await ScalarAsync(conn, tx, """
            SELECT
                (SELECT COUNT(DISTINCT c.relname)
                 FROM pg_trigger t
                 INNER JOIN pg_class c ON c.oid = t.tgrelid
                 INNER JOIN pg_namespace n ON n.oid = c.relnamespace
                 INNER JOIN pg_proc p ON p.oid = t.tgfoid
                 INNER JOIN pg_namespace pn ON pn.oid = p.pronamespace
                 WHERE n.nspname = @s
                   AND c.relname = ANY(@tables)
                   AND t.tgname = @trg
                   AND NOT t.tgisinternal
                   AND t.tgenabled IN ('O', 'A')
                   AND (t.tgtype & 23) = 23
                   AND (t.tgtype & 64) = 0
                   AND t.tgqual IS NULL
                   AND COALESCE(cardinality(t.tgattr::int2[]), 0) = 0
                   AND pn.nspname = @s
                   AND p.proname = @fn
                   AND p.pronargs = 0
                   AND p.prosrc ~ @ver) = @expected
              AND EXISTS (
                 SELECT 1
                 FROM pg_trigger t
                 INNER JOIN pg_class c ON c.oid = t.tgrelid
                 INNER JOIN pg_namespace n ON n.oid = c.relnamespace
                 INNER JOIN pg_proc p ON p.oid = t.tgfoid
                 INNER JOIN pg_namespace pn ON pn.oid = p.pronamespace
                 WHERE n.nspname = @s
                   AND c.relname = @ownerTable
                   AND t.tgname = @ownerTrg
                   AND NOT t.tgisinternal
                   AND t.tgenabled IN ('O', 'A')
                   AND (t.tgtype & 11) = 11
                   AND (t.tgtype & 64) = 0
                   AND t.tgqual IS NULL
                   AND COALESCE(cardinality(t.tgattr::int2[]), 0) = 0
                   AND pn.nspname = @s
                   AND p.proname = @ownerFn
                   AND p.pronargs = 0
                   AND p.prosrc ~ @ver);
            """, ct,
            ("expected", GuardedTables.Count),
            ("s", _schema),
            ("tables", GuardedTables.ToArray()),
            ("trg", GuardTriggerName),
            ("fn", GuardFunctionName),
            ("ownerTable", OwnersTableName),
            ("ownerTrg", OwnerDeleteGuardTriggerName),
            ("ownerFn", OwnerDeleteGuardFunctionName),
            ("ver", GuardFunctionVersionRegex)).ConfigureAwait(false) is true;

    private async Task<bool> TablesReadyAsync(NpgsqlConnection conn, CancellationToken ct)
        => await ScalarAsync(conn, null, """
            SELECT (SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = @s AND table_name = @e
                    AND column_name IN ('entry_key', 'expires_at', 'updated_at')) = 3
               AND (SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = @s AND table_name = @o
                    AND column_name IN ('instance_id', 'root_id', 'pool', 'tenant_id', 'seat_id', 'seat_hash', 'created_at', 'erased_at')) = 8;
            """, ct, ("s", _schema), ("e", ErasuresTableName), ("o", OwnersTableName)).ConfigureAwait(false) is true;

    private async Task VerifyWriteAccessAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            await ExecAsync(conn, tx, $"""
                INSERT INTO {_erasuresTable} (entry_key, expires_at, updated_at)
                VALUES ('__tamma_seat_probe__', NOW() + INTERVAL '1 minute', NOW())
                ON CONFLICT (entry_key) DO UPDATE SET updated_at = NOW();
                DELETE FROM {_erasuresTable} WHERE entry_key = '__tamma_seat_probe__';
                INSERT INTO {_ownersTable} (instance_id, root_id, pool, tenant_id, seat_id, seat_hash, created_at)
                VALUES ('__tamma_owner_probe__', '__tamma_owner_probe__', 'probe', NULL, NULL, '', NOW())
                ON CONFLICT (instance_id) DO UPDATE SET erased_at = NOW();
                DELETE FROM {_ownersTable} WHERE instance_id = '__tamma_owner_probe__';
                """, ct).ConfigureAwait(false);
        }
        finally { try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { } }
    }

    private void EnsureReadyForRequest()
    {
        if (!_initialized || !_triggersHealthy)
            throw new SeatBusyException(_failureReason ?? "Seat erasure store is not initialized or triggers are unavailable.");
    }

    public async Task ReserveOwnerAsync(
        string instanceId, string rootId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct,
        string? parentId = null)
    {
        if (string.IsNullOrWhiteSpace(instanceId) || string.IsNullOrWhiteSpace(rootId)
            || string.IsNullOrWhiteSpace(pool) || string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(seatId))
            throw new SeatOwnerConflictException("Ownership identifiers must be non-empty.");

        if (!_initialized)
            throw new SeatBusyException(_failureReason ?? "Seat erasure store is not initialized.");
        var seatHash = SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId);
        var lockKey = SeatErasureKeys.ComputeAdvisoryLockKey(pool, tenantId, seatId);
        var now = _time.GetUtcNow().UtcDateTime;
        var isChild = !string.Equals(instanceId, rootId, StringComparison.Ordinal) || !string.IsNullOrWhiteSpace(parentId);
        bool? triggerCheckResult = null;

        try
        {
            await RunTimedTxAsync(timeout, ct, async (conn, tx, opCt) =>
            {
                await ExecAsync(conn, tx, $"SET LOCAL lock_timeout = '{ClampMs(timeout)}ms'; SELECT pg_advisory_xact_lock_shared(@k);", opCt, ("k", lockKey))
                    .ConfigureAwait(false);

                if (!await CheckGuardsReadyOnConnAsync(conn, tx, opCt).ConfigureAwait(false))
                {
                    triggerCheckResult = false;
                    throw new SeatBusyException("One or more seat-erasure database triggers are missing or disabled.");
                }
                triggerCheckResult = true;

                if (await ScalarAsync(conn, tx, $"SELECT EXISTS (SELECT 1 FROM {_erasuresTable} WHERE entry_key = @k AND expires_at > @now);", opCt,
                        ("k", SeatErasureKeys.SeatMarkKey(seatHash)), ("now", now)).ConfigureAwait(false) is true)
                    throw new SeatErasedException("Seat erasure mark is active.");

                if (isChild)
                {
                    var ancestors = new HashSet<string>(StringComparer.Ordinal) { rootId };
                    if (!string.IsNullOrWhiteSpace(parentId)) ancestors.Add(parentId);
                    var orderedAncestors = ancestors.OrderBy(x => x, StringComparer.Ordinal).ToArray();

                    var foundAncestors = 0;
                    await using (var ancCmd = BuildCmd(conn, tx, $"""
                        SELECT instance_id, pool, tenant_id, seat_id, erased_at
                        FROM {_ownersTable}
                        WHERE instance_id = ANY(@anc)
                        ORDER BY instance_id
                        FOR SHARE;
                        """, ("anc", orderedAncestors)))
                    await using (var ar = await ancCmd.ExecuteReaderAsync(opCt).ConfigureAwait(false))
                    {
                        while (await ar.ReadAsync(opCt).ConfigureAwait(false))
                        {
                            foundAncestors++;
                            var ancPool = ar.GetString(1);
                            var ancTenant = ar.IsDBNull(2) ? null : ar.GetString(2);
                            var ancSeat = ar.IsDBNull(3) ? null : ar.GetString(3);
                            var ancErasedNull = ar.IsDBNull(4);
                            if (!ancErasedNull)
                                throw new SeatErasedException("Parent or root owner row is erased.");
                            if (!string.Equals(ancPool, pool, StringComparison.Ordinal)
                                || !string.Equals(ancTenant, tenantId, StringComparison.Ordinal)
                                || !string.Equals(ancSeat, seatId, StringComparison.Ordinal))
                                throw new SeatOwnerConflictException("Parent or root owner row does not match caller.");
                        }
                    }

                    if (foundAncestors != orderedAncestors.Length)
                        throw new SeatOwnerConflictException("Parent or root owner row is missing.");
                }

                var exists = false;
                await using (var checkCmd = BuildCmd(conn, tx, $"""
                    SELECT root_id, pool, tenant_id, seat_id, erased_at
                    FROM {_ownersTable}
                    WHERE instance_id = @id
                    FOR UPDATE;
                    """, ("id", instanceId)))
                await using (var r = await checkCmd.ExecuteReaderAsync(opCt).ConfigureAwait(false))
                {
                    if (await r.ReadAsync(opCt).ConfigureAwait(false))
                    {
                        exists = true;
                        var curRoot = r.GetString(0);
                        var curPool = r.GetString(1);
                        var curTenant = r.IsDBNull(2) ? null : r.GetString(2);
                        var curSeat = r.IsDBNull(3) ? null : r.GetString(3);
                        var erasedAtNull = r.IsDBNull(4);
                        if (!erasedAtNull)
                            throw new SeatErasedException("Instance owner row is erased.");
                        if (!string.Equals(curRoot, rootId, StringComparison.Ordinal)
                            || !string.Equals(curPool, pool, StringComparison.Ordinal)
                            || !string.Equals(curTenant, tenantId, StringComparison.Ordinal)
                            || !string.Equals(curSeat, seatId, StringComparison.Ordinal))
                            throw new SeatOwnerConflictException("Existing owner row does not match caller.");
                    }
                }

                if (!exists)
                {
                    await ExecAsync(conn, tx, $"""
                        INSERT INTO {_ownersTable} (instance_id, root_id, pool, tenant_id, seat_id, seat_hash, created_at)
                        VALUES (@id, @rootId, @pool, @tenant, @seat, @hash, @now);
                        """, opCt,
                        ("id", instanceId), ("rootId", rootId), ("pool", pool), ("tenant", tenantId), ("seat", seatId), ("hash", seatHash), ("now", now))
                        .ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            if (triggerCheckResult is { } ok)
                await SetTriggerHealthAsync(ok, ok ? null : "seat_erasure_triggers_missing", CancellationToken.None).ConfigureAwait(false);
        }
    }

    public Task<string?> TryGetRootIdAsync(string instanceId, CancellationToken ct)
        => WithConnAsync(async conn =>
            await ScalarAsync(conn, null, $"SELECT root_id FROM {_ownersTable} WHERE instance_id = @id;", ct, ("id", instanceId)).ConfigureAwait(false)
                is string s && s.Length > 0 ? s : null, ct);

    public Task<bool> IsInstanceErasedAsync(string instanceId, CancellationToken ct)
        => WithConnAsync(async conn =>
            await ScalarAsync(conn, null,
                $"SELECT EXISTS (SELECT 1 FROM {_ownersTable} WHERE instance_id = @id AND erased_at IS NOT NULL);",
                ct, ("id", instanceId)).ConfigureAwait(false) is true, ct);

    public Task<IReadOnlySet<string>> GetErasedInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
    {
        if (instanceIds.Count == 0)
            return Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal));
        return WithConnAsync<IReadOnlySet<string>>(async conn =>
        {
            var erased = new HashSet<string>(StringComparer.Ordinal);
            await using var cmd = BuildCmd(conn, null,
                $"SELECT instance_id FROM {_ownersTable} WHERE instance_id = ANY(@ids) AND erased_at IS NOT NULL;",
                ("ids", instanceIds.Distinct(StringComparer.Ordinal).ToArray()));
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                erased.Add(r.GetString(0));
            return erased;
        }, ct);
    }

    private async Task LockClaimsInOrderAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string[] instanceIds, IReadOnlyList<RunClaimLease> leases, CancellationToken ct)
    {
        var allIds = new HashSet<string>(instanceIds, StringComparer.Ordinal);
        foreach (var l in leases) allIds.Add(l.InstanceId);
        if (allIds.Count == 0) return;
        var sorted = allIds.OrderBy(x => x, StringComparer.Ordinal).ToArray();

        var generations = new Dictionary<string, long>(StringComparer.Ordinal);
        await using (var cmd = BuildCmd(conn, tx, $"""
            SELECT instance_id, generation
            FROM {_claimsTable}
            WHERE instance_id = ANY(@ids)
            ORDER BY instance_id
            FOR UPDATE;
            """, ("ids", sorted)))
        await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                generations[r.GetString(0)] = r.GetInt64(1);
        }

        foreach (var lease in leases)
        {
            if (!generations.TryGetValue(lease.InstanceId, out var currentGen))
                throw new RunClaimLostException(lease.InstanceId, lease.Generation);
            if (currentGen != lease.Generation)
                throw new RunClaimLostException(lease.InstanceId, lease.Generation, currentGen);
        }
    }

    public async Task CleanupHalfStartedChildAsync(
        string childId, string parentId, string rootId, string expectedDefinitionId,
        string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct, IServiceProvider? services = null)
    {
        if (string.IsNullOrWhiteSpace(childId) || string.IsNullOrWhiteSpace(parentId) || string.IsNullOrWhiteSpace(rootId)
            || string.IsNullOrWhiteSpace(expectedDefinitionId) || string.IsNullOrWhiteSpace(pool)
            || string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(seatId))
            throw new SeatOwnerConflictException("Child cleanup identifiers must be non-empty.");

        EnsureReadyForRequest();
        var leases = WorkflowRunClaimContext.CurrentLeases;
        await RunTimedTxAsync(timeout, ct, async (conn, tx, opCt) =>
        {
            // Canonical lock order: claims -> instances -> bookmarks -> owners.
            await LockClaimsInOrderAsync(conn, tx, new[] { childId }, leases, opCt).ConfigureAwait(false);

            if (await ScalarAsync(conn, tx,
                $"SELECT EXISTS (SELECT 1 FROM {_claimsTable} WHERE instance_id = @id AND claimed_bookmark_id IS NOT NULL);",
                opCt, ("id", childId)).ConfigureAwait(false) is true)
                throw new SeatOwnerConflictException("Child instance has a pending bookmark claim.");

            await using (var instCmd = BuildCmd(conn, tx, $"""
                SELECT "ParentWorkflowInstanceId", "DefinitionId", "Status", "SubStatus", "Data", "DataCompressionAlgorithm"
                FROM {_instancesTable}
                WHERE "Id" = @id
                FOR UPDATE;
                """, ("id", childId)))
            await using (var r = await instCmd.ExecuteReaderAsync(opCt).ConfigureAwait(false))
            {
                if (await r.ReadAsync(opCt).ConfigureAwait(false))
                {
                    var curParent = r.IsDBNull(0) ? null : r.GetString(0);
                    var curDef = r.IsDBNull(1) ? null : r.GetString(1);
                    var curStatus = r.IsDBNull(2) ? null : r.GetString(2);
                    var curSubStatus = r.IsDBNull(3) ? null : r.GetString(3);
                    var data = r.IsDBNull(4) ? null : r.GetString(4);
                    var compression = r.IsDBNull(5) ? null : r.GetString(5);
                    if (!string.Equals(curParent, parentId, StringComparison.Ordinal)
                        || !string.Equals(curDef, expectedDefinitionId, StringComparison.Ordinal))
                        throw new SeatOwnerConflictException("Child instance parent or definition does not match.");
                    if (!string.Equals(curStatus, nameof(WorkflowStatus.Running), StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(curSubStatus, nameof(WorkflowSubStatus.Pending), StringComparison.OrdinalIgnoreCase))
                        throw new SeatOwnerConflictException("Child instance is not in its unstarted pending state.");
                    var rawJson = data;
                    if (!string.IsNullOrWhiteSpace(rawJson)
                        && !string.IsNullOrWhiteSpace(compression)
                        && !string.Equals(compression, "None", StringComparison.OrdinalIgnoreCase))
                    {
                        var resolver = services?.GetService<Elsa.Common.ICompressionCodecResolver>();
                        if (resolver is null)
                            throw new SeatOwnerConflictException("Child instance state cannot be decompressed.");
                        try
                        {
                            rawJson = await resolver.Resolve(compression).DecompressAsync(rawJson, opCt).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            throw new SeatOwnerConflictException("Child instance state cannot be decompressed.");
                        }
                    }
                    if (!SeatErasureErrors.IsUnstartedInitialChildData(rawJson, ElsaBrainCellBridgeService.InitialChildProperties))
                        throw new SeatOwnerConflictException("Child instance state is unreadable or already started.");
                    if (services?.GetService<IWorkflowStateSerializer>() is { } stateSerializer)
                    {
                        Elsa.Workflows.State.WorkflowState? parsedState;
                        try
                        {
                            parsedState = stateSerializer.Deserialize(rawJson!);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            throw new SeatOwnerConflictException("Child instance state is unreadable or already started.");
                        }
                        if (parsedState is null
                            || parsedState.SubStatus != WorkflowSubStatus.Pending
                            || parsedState.ExecutionLogSequence > 0
                            || parsedState.Incidents.Count > 0
                            || parsedState.ActivityExecutionContexts.Count > 0
                            || parsedState.Bookmarks.Count > 0
                            || parsedState.Properties is null
                            || !parsedState.Properties.Keys.All(ElsaBrainCellBridgeService.InitialChildProperties.Contains))
                            throw new SeatOwnerConflictException("Child instance state is unreadable or already started.");
                    }
                }
            }

            var bmIds = await LockBookmarkIdsAsync(conn, tx, new[] { childId }, opCt).ConfigureAwait(false);
            if (bmIds.Length > 0)
                throw new SeatOwnerConflictException("Child instance already has bookmarks.");

            await using (var ownerCmd = BuildCmd(conn, tx, $"""
                SELECT root_id, pool, tenant_id, seat_id, erased_at
                FROM {_ownersTable}
                WHERE instance_id = @id
                FOR UPDATE;
                """, ("id", childId)))
            await using (var r = await ownerCmd.ExecuteReaderAsync(opCt).ConfigureAwait(false))
            {
                if (!await r.ReadAsync(opCt).ConfigureAwait(false))
                    throw new SeatOwnerConflictException("Child instance has no active owner row.");
                if (!r.IsDBNull(4))
                    throw new SeatErasedException("Child instance owner is erased.");
                if (!string.Equals(r.GetString(0), rootId, StringComparison.Ordinal)
                    || !string.Equals(r.GetString(1), pool, StringComparison.Ordinal)
                    || !string.Equals(r.IsDBNull(2) ? null : r.GetString(2), tenantId, StringComparison.Ordinal)
                    || !string.Equals(r.IsDBNull(3) ? null : r.GetString(3), seatId, StringComparison.Ordinal))
                    throw new SeatOwnerConflictException("Child instance owner does not match.");
            }

            await DeleteTablesLockedInTxAsync(
                conn, tx, new[] { childId }, bmIds,
                deleteOwnerRows: false, preserveErasedOwners: false, opCt).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    public Task<bool> IsSeatErasedAsync(string pool, string tenantId, string seatId, CancellationToken ct)
        => WithConnAsync(async conn => await ScalarAsync(conn, null,
            $"SELECT EXISTS (SELECT 1 FROM {_erasuresTable} WHERE entry_key = @k AND expires_at > @now);", ct,
            ("k", SeatErasureKeys.SeatMarkKey(SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId))),
            ("now", _time.GetUtcNow().UtcDateTime)).ConfigureAwait(false) is true, ct);

    public Task MarkSeatErasedAsync(string pool, string tenantId, string seatId, TimeSpan grace, CancellationToken ct)
        => WithConnAsync(conn => ExecAsync(conn, null, $"""
            INSERT INTO {_erasuresTable} (entry_key, expires_at, updated_at) VALUES (@k, @exp, @now)
            ON CONFLICT (entry_key) DO UPDATE SET expires_at = GREATEST({_erasuresTable}.expires_at, EXCLUDED.expires_at), updated_at = @now;
            """, ct,
            ("k", SeatErasureKeys.SeatMarkKey(SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId))),
            ("exp", (_time.GetUtcNow() + grace).UtcDateTime),
            ("now", _time.GetUtcNow().UtcDateTime)), ct);

    public async Task AcquireAndReleaseExclusiveSeatBarrierAsync(
        string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct)
    {
        EnsureReadyForRequest();
        var lockKey = SeatErasureKeys.ComputeAdvisoryLockKey(pool, tenantId, seatId);
        await RunTimedTxAsync(timeout, ct, (conn, tx, opCt) =>
            ExecAsync(conn, tx, $"SET LOCAL lock_timeout = '{ClampMs(timeout)}ms'; SELECT pg_advisory_xact_lock(@k);", opCt, ("k", lockKey)))
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> MarkSeatOwnersErasedAndListIdsAsync(
        string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct)
    {
        EnsureReadyForRequest();
        var hash = SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId);
        var now = _time.GetUtcNow().UtcDateTime;
        var ids = new List<string>();

        await RunTimedTxAsync(timeout, ct, async (conn, tx, opCt) =>
        {
            await ExecAsync(conn, tx, $"SET LOCAL lock_timeout = '{ClampMs(timeout)}ms';", opCt).ConfigureAwait(false);
            await using var cmd = BuildCmd(conn, tx, $"""
                WITH locked AS (
                    SELECT instance_id
                    FROM {_ownersTable}
                    WHERE seat_hash = @h
                    ORDER BY instance_id
                    FOR UPDATE
                )
                UPDATE {_ownersTable} o
                SET erased_at = @now
                FROM locked
                WHERE o.instance_id = locked.instance_id
                RETURNING o.instance_id;
                """, ("h", hash), ("now", now));
            await using var r = await cmd.ExecuteReaderAsync(opCt).ConfigureAwait(false);
            while (await r.ReadAsync(opCt).ConfigureAwait(false))
                ids.Add(r.GetString(0));
        }).ConfigureAwait(false);

        ids.Sort(StringComparer.Ordinal);
        return ids;
    }

    public async Task<long> DeleteInstancesByIdsAsync(
        IReadOnlyCollection<string> instanceIds, bool deleteOwnerRows,
        CancellationToken ct, IServiceProvider? services = null,
        bool preserveErasedOwners = false, IList<string>? deletedBookmarkIds = null,
        (string Pool, string TenantId, string SeatId)? seatBarrier = null)
    {
        if (instanceIds.Count == 0) return 0;
        EnsureReadyForRequest();
        var ids = instanceIds.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var leases = WorkflowRunClaimContext.CurrentLeases;

        await using var conn = new NpgsqlConnection(_connectionString);
        try { await conn.OpenAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or System.Net.Sockets.SocketException or IOException)
        { throw new SeatBusyException("PostgreSQL delete could not open connection.", ex); }
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            if (seatBarrier is { } sb && !string.IsNullOrWhiteSpace(sb.Pool)
                && !string.IsNullOrWhiteSpace(sb.TenantId) && !string.IsNullOrWhiteSpace(sb.SeatId))
            {
                var seatHash = SeatErasureKeys.ComputeSeatHash(sb.Pool, sb.TenantId, sb.SeatId);
                var seatLockKey = SeatErasureKeys.ComputeAdvisoryLockKey(sb.Pool, sb.TenantId, sb.SeatId);
                await ExecAsync(conn, tx, "SET LOCAL lock_timeout = '5000ms'; SELECT pg_advisory_xact_lock_shared(@k);", ct, ("k", seatLockKey))
                    .ConfigureAwait(false);
                if (await ScalarAsync(conn, tx, $"SELECT EXISTS (SELECT 1 FROM {_erasuresTable} WHERE entry_key = @ek AND expires_at > @now);", ct,
                        ("ek", SeatErasureKeys.SeatMarkKey(seatHash)), ("now", _time.GetUtcNow().UtcDateTime)).ConfigureAwait(false) is true)
                    throw new SeatErasedException("Seat erasure mark is active; leaving run to seat eraser.");
            }

            // Canonical lock order: claims -> instances -> bookmarks -> owners.
            await LockClaimsInOrderAsync(conn, tx, ids, leases, ct).ConfigureAwait(false);

            await ExecAsync(conn, tx, $"""
                SELECT "Id" FROM {_instancesTable} WHERE "Id" = ANY(@ids) ORDER BY "Id" FOR UPDATE;
                """, ct, ("ids", ids)).ConfigureAwait(false);

            var bmIds = await LockBookmarkIdsAsync(conn, tx, ids, ct).ConfigureAwait(false);
            if (deletedBookmarkIds is not null)
                foreach (var b in bmIds) deletedBookmarkIds.Add(b);

            if (deleteOwnerRows || preserveErasedOwners)
            {
                await using var ownerCmd = BuildCmd(conn, tx, $"""
                    SELECT instance_id, erased_at
                    FROM {_ownersTable}
                    WHERE instance_id = ANY(@ids)
                    ORDER BY instance_id
                    FOR UPDATE;
                    """, ("ids", ids));
                await using var or = await ownerCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await or.ReadAsync(ct).ConfigureAwait(false))
                {
                    if (preserveErasedOwners && !or.IsDBNull(1))
                        throw new SeatErasedException("Instance owner row is erased; leaving run to seat eraser.");
                }
            }

            var deleted = await DeleteTablesLockedInTxAsync(
                conn, tx, ids, bmIds, deleteOwnerRows, preserveErasedOwners, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return deleted;
        }
        catch (PostgresException ex) when (string.Equals(ex.SqlState, SeatErasureErrors.ErasedSqlState, StringComparison.Ordinal))
        {
            try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or System.Net.Sockets.SocketException or IOException)
        {
            try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            throw new SeatBusyException("PostgreSQL delete could not complete cleanly.", ex);
        }
        catch { try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { } throw; }
    }

    private async Task<string[]> LockBookmarkIdsAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string[] instanceIds, CancellationToken ct)
    {
        var bmIds = new List<string>();
        await using var cmd = BuildCmd(conn, tx, $"""
            SELECT "Id"
            FROM {_bookmarksTable}
            WHERE "WorkflowInstanceId" = ANY(@ids)
            ORDER BY "Id"
            FOR UPDATE;
            """, ("ids", instanceIds));
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            bmIds.Add(r.GetString(0));
        return bmIds.ToArray();
    }

    private async Task<long> DeleteTablesLockedInTxAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string[] ids, string[] bmIds,
        bool deleteOwnerRows, bool preserveErasedOwners, CancellationToken ct)
    {
        // Delete queue items attached directly or via one of the run's bookmarks, and verify none
        // remain in this same transaction BEFORE deleting the bookmarks.
        await ExecAsync(conn, tx, $"""
            DELETE FROM {_bookmarkQueueItemsTable}
            WHERE "WorkflowInstanceId" = ANY(@ids)
               OR (cardinality(@bmIds::text[]) > 0 AND "BookmarkId" = ANY(@bmIds));
            """, ct, ("ids", ids), ("bmIds", bmIds)).ConfigureAwait(false);

        if (await ScalarAsync(conn, tx, $"""
            SELECT EXISTS (
                SELECT 1 FROM {_bookmarkQueueItemsTable}
                WHERE "WorkflowInstanceId" = ANY(@ids)
                   OR (cardinality(@bmIds::text[]) > 0 AND "BookmarkId" = ANY(@bmIds))
            );
            """, ct, ("ids", ids), ("bmIds", bmIds)).ConfigureAwait(false) is true)
        {
            throw new SeatBusyException("Bookmark queue items remained before bookmark deletion.");
        }

        await ExecAsync(conn, tx, $"""DELETE FROM {_bookmarksTable} WHERE "WorkflowInstanceId" = ANY(@ids);""", ct, ("ids", ids)).ConfigureAwait(false);
        await ExecAsync(conn, tx, $"""DELETE FROM {_inboxMessagesTable} WHERE "WorkflowInstanceId" = ANY(@ids);""", ct, ("ids", ids)).ConfigureAwait(false);
        await ExecAsync(conn, tx, $"""DELETE FROM {_activityRecordsTable} WHERE "WorkflowInstanceId" = ANY(@ids);""", ct, ("ids", ids)).ConfigureAwait(false);
        await ExecAsync(conn, tx, $"""DELETE FROM {_executionLogsTable} WHERE "WorkflowInstanceId" = ANY(@ids);""", ct, ("ids", ids)).ConfigureAwait(false);
        var deleted = await ExecAsync(conn, tx, $"""DELETE FROM {_instancesTable} WHERE "Id" = ANY(@ids);""", ct, ("ids", ids)).ConfigureAwait(false);
        await ExecAsync(conn, tx, $"DELETE FROM {_claimsTable} WHERE instance_id = ANY(@ids);", ct, ("ids", ids)).ConfigureAwait(false);

        if (deleteOwnerRows)
        {
            var ownerSql = preserveErasedOwners
                ? $"DELETE FROM {_ownersTable} WHERE instance_id = ANY(@ids) AND erased_at IS NULL;"
                : $"DELETE FROM {_ownersTable} WHERE instance_id = ANY(@ids);";
            await ExecAsync(conn, tx, ownerSql, ct, ("ids", ids)).ConfigureAwait(false);
        }

        return deleted;
    }

    /// <summary>Statement timeout for <see cref="CountUnownedBrainRowsAsync"/>. Exposed internally for timeout tests.</summary>
    internal TimeSpan UnownedScanTimeout { get; set; } = TimeSpan.FromSeconds(3);

    public async Task<long> CountUnownedBrainRowsAsync(int limit, CancellationToken ct, IServiceProvider? services = null)
    {
        if (limit <= 0) return 0L;
        EnsureReadyForRequest();
        var bounded = Math.Clamp(limit, 1, 10_000);
        long count = 0;
        var timeout = UnownedScanTimeout;
        // Let PostgreSQL's own SET LOCAL statement_timeout fire before the client cancellation fallback
        // (while still honoring the caller's cancellation token / erase deadline).
        await RunTimedTxAsync(timeout + TimeSpan.FromSeconds(2), ct, async (conn, tx, opCt) =>
        {
            await ExecAsync(conn, tx, $"SET LOCAL statement_timeout = '{ClampMs(timeout)}ms';", opCt).ConfigureAwait(false);
            count = Convert.ToInt64(await ScalarAsync(conn, tx, $"""
                SELECT
                    (SELECT COUNT(*) FROM (
                        SELECT 1
                        FROM {_instancesTable} w
                        WHERE w."Id" LIKE '{SeatErasureKeys.BrainInstanceIdPrefix}%'
                          AND NOT EXISTS (SELECT 1 FROM {_ownersTable} o WHERE o.instance_id = w."Id")
                        LIMIT @lim
                    ) wi)
                  + (SELECT COUNT(*) FROM (
                        SELECT 1
                        FROM {_claimsTable} c
                        WHERE c.instance_id LIKE '{SeatErasureKeys.BrainInstanceIdPrefix}%'
                          AND NOT EXISTS (SELECT 1 FROM {_ownersTable} o WHERE o.instance_id = c.instance_id)
                        LIMIT @lim
                    ) ci);
                """, opCt, ("lim", bounded)).ConfigureAwait(false));
        }).ConfigureAwait(false);
        return count;
    }

    public Task<bool> AnyInstanceRowsExistAsync(
        IReadOnlyCollection<string> instanceIds, CancellationToken ct, IServiceProvider? services = null,
        IReadOnlyCollection<string>? bookmarkIds = null)
        => instanceIds.Count == 0 ? Task.FromResult(false) : WithConnAsync(async conn => await ScalarAsync(conn, null, $"""
            SELECT EXISTS (SELECT 1 FROM {_instancesTable} WHERE "Id" = ANY(@ids))
                OR EXISTS (SELECT 1 FROM {_bookmarksTable} WHERE "WorkflowInstanceId" = ANY(@ids))
                OR EXISTS (SELECT 1 FROM {_bookmarkQueueItemsTable} WHERE "WorkflowInstanceId" = ANY(@ids)
                    OR (cardinality(@bmIds::text[]) > 0 AND "BookmarkId" = ANY(@bmIds)))
                OR EXISTS (SELECT 1 FROM {_inboxMessagesTable} WHERE "WorkflowInstanceId" = ANY(@ids))
                OR EXISTS (SELECT 1 FROM {_activityRecordsTable} WHERE "WorkflowInstanceId" = ANY(@ids))
                OR EXISTS (SELECT 1 FROM {_executionLogsTable} WHERE "WorkflowInstanceId" = ANY(@ids))
                OR EXISTS (SELECT 1 FROM {_claimsTable} WHERE instance_id = ANY(@ids));
            """, ct,
            ("ids", instanceIds.ToArray()),
            ("bmIds", bookmarkIds?.ToArray() ?? Array.Empty<string>())).ConfigureAwait(false) is true, ct);

    public Task ClearErasedOwnerIdentifiersAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
        => instanceIds.Count == 0 ? Task.CompletedTask : WithConnAsync(conn => ExecAsync(conn, null, $"""
            WITH locked AS (
                SELECT instance_id
                FROM {_ownersTable}
                WHERE instance_id = ANY(@ids)
                ORDER BY instance_id
                FOR UPDATE
            )
            UPDATE {_ownersTable} o
            SET tenant_id = NULL, seat_id = NULL
            FROM locked
            WHERE o.instance_id = locked.instance_id;
            """,
            ct, ("ids", instanceIds.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray())), ct);

    public async Task<int> RunSecondPassBatchAsync(
        string pool, DateTimeOffset erasedBefore, int limit, CancellationToken ct, IServiceProvider? services = null)
    {
        EnsureReadyForRequest();
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        // Read candidate ids without holding owner locks across earlier tables.
        var candidates = new List<string>();
        await using (var sel = BuildCmd(conn, null, $"""
            SELECT instance_id
            FROM {_ownersTable}
            WHERE pool = @p AND erased_at IS NOT NULL AND erased_at <= @c
            ORDER BY instance_id
            LIMIT @l;
            """, ("p", pool), ("c", erasedBefore.UtcDateTime), ("l", limit)))
        await using (var r = await sel.ExecuteReaderAsync(ct).ConfigureAwait(false))
            while (await r.ReadAsync(ct).ConfigureAwait(false)) candidates.Add(r.GetString(0));

        if (candidates.Count == 0) return 0;

        var candidateArr = candidates.ToArray();
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            // Canonical lock order: claims -> instances -> bookmarks -> owners.
            await LockClaimsInOrderAsync(conn, tx, candidateArr, Array.Empty<RunClaimLease>(), ct).ConfigureAwait(false);

            await ExecAsync(conn, tx, $"""
                SELECT "Id" FROM {_instancesTable} WHERE "Id" = ANY(@ids) ORDER BY "Id" FOR UPDATE;
                """, ct, ("ids", candidateArr)).ConfigureAwait(false);

            var bmByInstance = new List<(string BookmarkId, string InstanceId)>();
            await using (var bmCmd = BuildCmd(conn, tx, $"""
                SELECT "Id", "WorkflowInstanceId"
                FROM {_bookmarksTable}
                WHERE "WorkflowInstanceId" = ANY(@ids)
                ORDER BY "Id"
                FOR UPDATE;
                """, ("ids", candidateArr)))
            await using (var br = await bmCmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
                while (await br.ReadAsync(ct).ConfigureAwait(false))
                    bmByInstance.Add((br.GetString(0), br.GetString(1)));

            var lockedIds = new List<string>();
            await using (var ownerCmd = BuildCmd(conn, tx, $"""
                SELECT instance_id
                FROM {_ownersTable}
                WHERE instance_id = ANY(@ids)
                  AND pool = @p AND erased_at IS NOT NULL AND erased_at <= @c
                ORDER BY instance_id
                FOR UPDATE SKIP LOCKED;
                """, ("ids", candidateArr), ("p", pool), ("c", erasedBefore.UtcDateTime)))
            await using (var or = await ownerCmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
                while (await or.ReadAsync(ct).ConfigureAwait(false)) lockedIds.Add(or.GetString(0));

            if (lockedIds.Count == 0)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return 0;
            }

            var lockedSet = new HashSet<string>(lockedIds, StringComparer.Ordinal);
            var lockedArr = lockedIds.ToArray();
            var lockedBmIds = bmByInstance.Where(x => lockedSet.Contains(x.InstanceId)).Select(x => x.BookmarkId).ToArray();
            await DeleteTablesLockedInTxAsync(
                conn, tx, lockedArr, lockedBmIds,
                deleteOwnerRows: true, preserveErasedOwners: false, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return lockedIds.Count;
        }
        catch { try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { } throw; }
    }

    public Task<int> PruneExpiredMarksAsync(CancellationToken ct)
        => WithConnAsync(async conn => (int)await ExecAsync(conn, null,
            $"DELETE FROM {_erasuresTable} WHERE expires_at <= @now;", ct, ("now", _time.GetUtcNow().UtcDateTime)).ConfigureAwait(false), ct);

    private static int ClampMs(TimeSpan timeout) => Math.Clamp((int)Math.Ceiling(timeout.TotalMilliseconds), 50, 12_000);

    private async Task<T> WithConnAsync<T>(Func<NpgsqlConnection, Task<T>> work, CancellationToken ct)
    {
        EnsureReadyForRequest();
        await using var conn = new NpgsqlConnection(_connectionString);
        try
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
            return await work(conn).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (string.Equals(ex.SqlState, SeatErasureErrors.ErasedSqlState, StringComparison.Ordinal))
        {
            throw;
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or System.Net.Sockets.SocketException or IOException)
        {
            throw new SeatBusyException("PostgreSQL seat operation could not complete.", ex);
        }
    }

    private async Task RunTimedTxAsync(TimeSpan timeout, CancellationToken ct, Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task> work)
    {
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadlineCts.CancelAfter(timeout);
        var opCt = deadlineCts.Token;
        await using var conn = new NpgsqlConnection(_connectionString);
        try { await conn.OpenAsync(opCt).ConfigureAwait(false); }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && deadlineCts.IsCancellationRequested)
        { throw new SeatBusyException("Timed out opening PostgreSQL connection for seat operation.", ex); }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or System.Net.Sockets.SocketException or IOException)
        { throw new SeatBusyException("Could not open PostgreSQL connection for seat operation.", ex); }

        await using var tx = await conn.BeginTransactionAsync(opCt).ConfigureAwait(false);
        try
        {
            await work(conn, tx, opCt).ConfigureAwait(false);
            await tx.CommitAsync(opCt).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (string.Equals(ex.SqlState, SeatErasureErrors.ErasedSqlState, StringComparison.Ordinal))
        {
            try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or System.Net.Sockets.SocketException or IOException)
        {
            try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            throw new SeatBusyException("PostgreSQL transaction could not complete.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && deadlineCts.IsCancellationRequested)
        {
            try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            throw new SeatBusyException("Timed out waiting for PostgreSQL seat operation.", ex);
        }
        catch { try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { } throw; }
    }

    private static NpgsqlCommand BuildCmd(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql, params (string Name, object Value)[] parameters)
    {
        var cmd = tx is null ? new NpgsqlCommand(sql, conn) : new NpgsqlCommand(sql, conn, tx);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    private static async Task<long> ExecAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
    {
        await using var cmd = BuildCmd(conn, tx, sql, parameters);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<object?> ScalarAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
    {
        await using var cmd = BuildCmd(conn, tx, sql, parameters);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
    }
}
