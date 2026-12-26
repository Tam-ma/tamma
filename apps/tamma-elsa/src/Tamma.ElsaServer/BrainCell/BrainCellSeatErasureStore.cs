using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>Thrown when a write is refused because the seat's erasure mark is active.</summary>
public sealed class SeatErasedException(string message) : InvalidOperationException(message);

/// <summary>Thrown when a seat lock or database operation exceeds the request deadline.</summary>
public sealed class SeatBusyException(string message, Exception? inner = null) : TimeoutException(message, inner);

/// <summary>Ambient context attached to START and child-creation writes so EF Core interceptors guard each write transaction.</summary>
public sealed record SeatWriteLease(
    string Pool,
    string SeatHash,
    long AdvisoryLockKey,
    ISeatErasureStore Store,
    TimeSpan LockTimeout);

/// <summary>Ambient <see cref="AsyncLocal{T}"/> holder for the active <see cref="SeatWriteLease"/>.</summary>
public static class SeatWriteContext
{
    private static readonly AsyncLocal<SeatWriteLease?> CurrentLease = new();

    public static SeatWriteLease? Current => CurrentLease.Value;

    public static IDisposable Push(SeatWriteLease lease)
    {
        var previous = CurrentLease.Value;
        CurrentLease.Value = lease;
        return new Scope(previous);
    }

    private sealed class Scope(SeatWriteLease? previous) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                CurrentLease.Value = previous;
        }
    }
}

/// <summary>Row returned when scanning instances that do not yet have an owner row.</summary>
public sealed record UnownedInstanceRow(string InstanceId, string DefinitionId, string? ParentWorkflowInstanceId);

/// <summary>Counters for seat-erasure diagnostics.</summary>
public sealed class SeatErasureMetrics : IDisposable
{
    public const string MeterName = "Tamma.BrainCell.SeatErasure";
    public const string UnreadableUnknownOwnerCounterName = "tamma.brain_cell.seat_erase.unreadable_unknown_owner";

    private readonly Meter _meter;
    private readonly Counter<long> _unreadableUnknownOwner;
    private long _unreadableUnknownOwnerCount;

    public SeatErasureMetrics()
    {
        _meter = new Meter(MeterName, "1.0.0");
        _unreadableUnknownOwner = _meter.CreateCounter<long>(
            UnreadableUnknownOwnerCounterName,
            description: "Workflow instances whose ownership could not be determined during owner backfill.");
    }

    public long UnreadableUnknownOwnerCount => Interlocked.Read(ref _unreadableUnknownOwnerCount);

    public void RecordUnreadableUnknownOwner()
    {
        Interlocked.Increment(ref _unreadableUnknownOwnerCount);
        _unreadableUnknownOwner.Add(1);
    }

    public void Dispose() => _meter.Dispose();
}

/// <summary>Key and hash helpers for seat erasure. Raw tenant/seat ids never enter the erasure mark table.</summary>
public static class SeatErasureKeys
{
    public static string ComputeSeatHash(string pool, string tenantId, string seatId)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{pool}\0{tenantId}\0{seatId}"))).ToLowerInvariant();

    public static long ComputeAdvisoryLockKey(string pool, string tenantId, string seatId)
        => BinaryPrimitives.ReadInt64LittleEndian(
            SHA256.HashData(Encoding.UTF8.GetBytes($"tamma:seat-erase:{ComputeSeatHash(pool, tenantId, seatId)}")).AsSpan(0, 8));

    public static string SeatMarkKey(string seatHash) => $"seat:{seatHash}";
    public static string BackfillDoneKey(string pool) => $"backfill:owners:done:{pool}";
}

/// <summary>
/// Backing store for per-run ownership (<c>tamma_brain_run_owners</c>), short-lived hashed seat
/// erasure marks (<c>tamma_brain_seat_erasures</c>), transaction-scoped seat barriers, and the
/// single shared delete path across all Elsa instance tables.
/// </summary>
public interface ISeatErasureStore
{
    bool IsReady { get; }
    string? FailureReason { get; }
    Task EnsureSchemaAsync(CancellationToken ct = default);

    Task ReserveOwnerAsync(
        string instanceId, string rootId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct);
    Task VerifySeatWriteInTransactionAsync(
        DbConnection? connection, DbTransaction? transaction, SeatWriteLease lease, CancellationToken ct);
    Task<string?> TryGetRootIdAsync(string instanceId, CancellationToken ct);

    Task<bool> IsSeatErasedAsync(string pool, string tenantId, string seatId, CancellationToken ct);
    Task MarkSeatErasedAsync(string pool, string tenantId, string seatId, TimeSpan grace, CancellationToken ct);
    Task AcquireAndReleaseExclusiveSeatBarrierAsync(
        string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct);
    Task<IReadOnlyList<string>> ListSeatInstanceIdsAsync(string pool, string tenantId, string seatId, CancellationToken ct);
    Task<long> DeleteInstancesByIdsAsync(
        IReadOnlyCollection<string> instanceIds,
        bool bumpClaims,
        bool deleteOwnerRows,
        CancellationToken ct,
        IServiceProvider? services = null);
    Task<bool> AnyInstanceRowsExistAsync(
        IReadOnlyCollection<string> instanceIds, CancellationToken ct, IServiceProvider? services = null);
    Task MarkOwnersErasedAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct);

    Task<IReadOnlyList<string>> ListErasedOwnerIdsBeforeAsync(DateTimeOffset erasedBefore, int limit, CancellationToken ct);
    Task<int> PruneExpiredMarksAsync(CancellationToken ct);

    Task<bool> IsOwnerBackfillDoneAsync(string pool, CancellationToken ct);
    Task MarkOwnerBackfillDoneAsync(string pool, CancellationToken ct);
    Task<IReadOnlyList<UnownedInstanceRow>> ListUnownedInstancesBatchAsync(
        string? afterId, int limit, CancellationToken ct, IServiceProvider? services = null);
    Task BackfillOwnerRowAsync(string instanceId, string rootId, string pool, string tenantId, string seatId, CancellationToken ct);
    Task<bool> RecordUnknownOwnerOnceAsync(string instanceId, string pool, CancellationToken ct);
    Task<bool> HasUnresolvedUnknownOwnersAsync(string pool, CancellationToken ct, IServiceProvider? services = null);
    Task<int> PruneResolvedUnknownOwnersAsync(string pool, CancellationToken ct, IServiceProvider? services = null);
}

/// <summary>In-memory implementation for unit tests without PostgreSQL.</summary>
public sealed class InMemorySeatErasureStore(TimeProvider? time = null, bool backfillDone = true) : ISeatErasureStore
{
    public sealed record OwnerRow(
        string InstanceId, string RootId, string Pool, string? TenantId, string? SeatId,
        string SeatHash, DateTimeOffset CreatedAt, DateTimeOffset? ErasedAt, DateTimeOffset? ReportedAt);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, OwnerRow> _owners = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _marks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _backfillDone = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _seatGates = new(StringComparer.Ordinal);

    public bool IsReady => true;
    public string? FailureReason => null;
    public IReadOnlyDictionary<string, OwnerRow> OwnersForTesting => _owners;
    public void ResetBackfillForTesting(string pool) => _backfillDone[pool] = false;
    public Task EnsureSchemaAsync(CancellationToken ct = default) => Task.CompletedTask;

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
        string instanceId, string rootId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct)
    {
        var hash = SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId);
        var gate = GateFor(hash);
        if (!await gate.WaitAsync(timeout, ct).ConfigureAwait(false))
            throw new SeatBusyException("Timed out waiting for seat lock.");
        try
        {
            if (IsMarkActive(hash)) throw new SeatErasedException("Seat erasure mark is active.");
            _owners.TryAdd(instanceId, new OwnerRow(instanceId, rootId, pool, tenantId, seatId, hash, _time.GetUtcNow(), null, null));
        }
        finally { gate.Release(); }
    }

    public async Task VerifySeatWriteInTransactionAsync(
        DbConnection? connection, DbTransaction? transaction, SeatWriteLease lease, CancellationToken ct)
    {
        var gate = GateFor(lease.SeatHash);
        if (!await gate.WaitAsync(lease.LockTimeout, ct).ConfigureAwait(false))
            throw new SeatBusyException("Timed out waiting for seat lock.");
        try { if (IsMarkActive(lease.SeatHash)) throw new SeatErasedException("Seat erasure mark is active."); }
        finally { gate.Release(); }
    }

    public Task<string?> TryGetRootIdAsync(string instanceId, CancellationToken ct)
        => Task.FromResult(_owners.TryGetValue(instanceId, out var row) ? row.RootId : null);

    public Task<bool> IsSeatErasedAsync(string pool, string tenantId, string seatId, CancellationToken ct)
        => Task.FromResult(IsMarkActive(SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId)));

    public Task MarkSeatErasedAsync(string pool, string tenantId, string seatId, TimeSpan grace, CancellationToken ct)
    {
        var key = SeatErasureKeys.SeatMarkKey(SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId));
        var expiresAt = _time.GetUtcNow() + grace;
        _marks.AddOrUpdate(key, expiresAt, (_, old) => old > expiresAt ? old : expiresAt);
        return Task.CompletedTask;
    }

    public async Task AcquireAndReleaseExclusiveSeatBarrierAsync(
        string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct)
    {
        var gate = GateFor(SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId));
        if (!await gate.WaitAsync(timeout, ct).ConfigureAwait(false))
            throw new SeatBusyException("Timed out waiting for exclusive seat barrier.");
        gate.Release();
    }

    public Task<IReadOnlyList<string>> ListSeatInstanceIdsAsync(string pool, string tenantId, string seatId, CancellationToken ct)
    {
        var hash = SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId);
        IReadOnlyList<string> ids = _owners.Values
            .Where(o => string.Equals(o.SeatHash, hash, StringComparison.Ordinal))
            .Select(o => o.InstanceId).OrderBy(id => id, StringComparer.Ordinal).ToList();
        return Task.FromResult(ids);
    }

    public async Task<long> DeleteInstancesByIdsAsync(
        IReadOnlyCollection<string> instanceIds, bool bumpClaims, bool deleteOwnerRows,
        CancellationToken ct, IServiceProvider? services = null)
    {
        if (instanceIds.Count == 0) return 0;
        var ids = instanceIds.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();

        if (services?.GetService<IRunClaimFence>() is InMemoryRunClaimFence memFence)
        {
            if (bumpClaims) memFence.BumpAndClearForDelete(ids);
            else
            {
                foreach (var lease in WorkflowRunClaimContext.CurrentLeases)
                    if (!await memFence.IsCurrentAsync(lease.InstanceId, lease.Generation, ct).ConfigureAwait(false))
                        throw new RunClaimLostException(lease.InstanceId, lease.Generation, -1);
            }
        }

        long deleted = 0;
        if (services is not null)
        {
            if (services.GetService<IBookmarkStore>() is { } bm)
                await bm.DeleteAsync(new BookmarkFilter { WorkflowInstanceIds = ids }, ct).ConfigureAwait(false);
            if (services.GetService<IBookmarkQueueStore>() is { } q)
                foreach (var id in ids)
                    await q.DeleteAsync(new BookmarkQueueFilter { WorkflowInstanceId = id }, ct).ConfigureAwait(false);
            if (services.GetService<IActivityExecutionStore>() is { } act)
                await act.DeleteManyAsync(new ActivityExecutionRecordFilter { WorkflowInstanceIds = ids }, ct).ConfigureAwait(false);
            if (services.GetService<IWorkflowExecutionLogStore>() is { } log)
                await log.DeleteManyAsync(new WorkflowExecutionLogRecordFilter { WorkflowInstanceIds = ids }, ct).ConfigureAwait(false);
            if (services.GetService<IWorkflowInstanceManager>() is { } mgr)
                deleted = await mgr.BulkDeleteAsync(new WorkflowInstanceFilter { Ids = ids }, ct).ConfigureAwait(false);
            else if (services.GetService<IWorkflowInstanceStore>() is { } inst)
                deleted = await inst.DeleteAsync(new WorkflowInstanceFilter { Ids = ids }, ct).ConfigureAwait(false);
        }

        if (!bumpClaims && services?.GetService<IRunClaimFence>() is InMemoryRunClaimFence clearFence)
        {
            foreach (var lease in WorkflowRunClaimContext.CurrentLeases)
                if (ids.Contains(lease.InstanceId, StringComparer.Ordinal))
                    await clearFence.ClearBookmarkClaimAsync(lease.InstanceId, lease.Generation, CancellationToken.None).ConfigureAwait(false);
        }

        if (deleteOwnerRows)
            foreach (var id in ids) _owners.TryRemove(id, out _);

        return deleted;
    }

    public async Task<bool> AnyInstanceRowsExistAsync(
        IReadOnlyCollection<string> instanceIds, CancellationToken ct, IServiceProvider? services = null)
    {
        if (instanceIds.Count == 0 || services is null) return false;
        var ids = instanceIds.ToList();
        return (services.GetService<IWorkflowInstanceStore>() is { } inst
                && (await inst.SummarizeManyAsync(new WorkflowInstanceFilter { Ids = ids }, ct).ConfigureAwait(false)).Any())
            || (services.GetService<IBookmarkStore>() is { } bm
                && (await bm.FindManyAsync(new BookmarkFilter { WorkflowInstanceIds = ids }, ct).ConfigureAwait(false)).Any());
    }

    public Task MarkOwnersErasedAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        foreach (var id in instanceIds)
            while (_owners.TryGetValue(id, out var cur)
                && !_owners.TryUpdate(id, cur with { TenantId = null, SeatId = null, ErasedAt = cur.ErasedAt ?? now }, cur)) { }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> ListErasedOwnerIdsBeforeAsync(DateTimeOffset erasedBefore, int limit, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<string>>(_owners.Values
            .Where(o => o.ErasedAt is { } at && at <= erasedBefore)
            .OrderBy(o => o.ErasedAt).ThenBy(o => o.InstanceId, StringComparer.Ordinal)
            .Take(limit).Select(o => o.InstanceId).ToList());

    public Task<int> PruneExpiredMarksAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var pruned = 0;
        foreach (var kv in _marks)
            if (kv.Value <= now && _marks.TryRemove(kv.Key, out _)) pruned++;
        return Task.FromResult(pruned);
    }

    public Task<bool> IsOwnerBackfillDoneAsync(string pool, CancellationToken ct)
        => Task.FromResult(_backfillDone.TryGetValue(pool, out var done) ? done : backfillDone);

    public Task MarkOwnerBackfillDoneAsync(string pool, CancellationToken ct)
    {
        _backfillDone[pool] = true;
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<UnownedInstanceRow>> ListUnownedInstancesBatchAsync(
        string? afterId, int limit, CancellationToken ct, IServiceProvider? services = null)
    {
        if (services?.GetService<IWorkflowInstanceStore>() is not { } store) return Array.Empty<UnownedInstanceRow>();
        var summaries = await store.SummarizeManyAsync(new WorkflowInstanceFilter(), ct).ConfigureAwait(false);
        return summaries
            .Where(s => !_owners.ContainsKey(s.Id) && (afterId is null || string.CompareOrdinal(s.Id, afterId) > 0))
            .OrderBy(s => s.Id, StringComparer.Ordinal).Take(limit)
            .Select(s => new UnownedInstanceRow(s.Id, s.DefinitionId, null)).ToList();
    }

    public Task BackfillOwnerRowAsync(string instanceId, string rootId, string pool, string tenantId, string seatId, CancellationToken ct)
    {
        var hash = SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId);
        _owners.TryAdd(instanceId, new OwnerRow(instanceId, rootId, pool, tenantId, seatId, hash, _time.GetUtcNow(), null, null));
        return Task.CompletedTask;
    }

    public Task<bool> RecordUnknownOwnerOnceAsync(string instanceId, string pool, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        return Task.FromResult(_owners.TryAdd(
            instanceId, new OwnerRow(instanceId, instanceId, pool, null, null, string.Empty, now, null, now)));
    }

    public async Task<bool> HasUnresolvedUnknownOwnersAsync(string pool, CancellationToken ct, IServiceProvider? services = null)
    {
        var unknownIds = _owners.Values
            .Where(o => o.ReportedAt is not null && o.ErasedAt is null && o.SeatHash.Length == 0 && o.Pool == pool)
            .Select(o => o.InstanceId).ToList();
        if (unknownIds.Count == 0) return false;
        if (services?.GetService<IWorkflowInstanceStore>() is not { } store) return true;
        return (await store.SummarizeManyAsync(new WorkflowInstanceFilter { Ids = unknownIds }, ct).ConfigureAwait(false)).Any();
    }

    public async Task<int> PruneResolvedUnknownOwnersAsync(string pool, CancellationToken ct, IServiceProvider? services = null)
    {
        var unknownIds = _owners.Values
            .Where(o => o.ReportedAt is not null && o.ErasedAt is null && o.SeatHash.Length == 0 && o.Pool == pool)
            .Select(o => o.InstanceId).ToList();
        if (unknownIds.Count == 0 || services?.GetService<IWorkflowInstanceStore>() is not { } store) return 0;
        var live = (await store.SummarizeManyAsync(new WorkflowInstanceFilter { Ids = unknownIds }, ct).ConfigureAwait(false))
            .Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var pruned = 0;
        foreach (var id in unknownIds)
            if (!live.Contains(id) && _owners.TryRemove(id, out _)) pruned++;
        return pruned;
    }
}

/// <summary>
/// PostgreSQL store for <c>"Elsa"."tamma_brain_run_owners"</c> and
/// <c>"Elsa"."tamma_brain_seat_erasures"</c>. Uses transaction-scoped advisory locks
/// (<c>pg_advisory_xact_lock_shared</c> / <c>pg_advisory_xact_lock</c>) on the saving/erasing
/// connection itself with bounded <c>lock_timeout</c> and connection-open deadlines.
/// </summary>
public sealed class PostgresSeatErasureStore : ISeatErasureStore
{
    public const string DefaultSchema = "Elsa";
    public const string ErasuresTableName = "tamma_brain_seat_erasures";
    public const string OwnersTableName = "tamma_brain_run_owners";
    public const string SchemaLockName = "tamma:seat-erasure:schema";

    private static readonly Regex SafeIdentifier = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);
    private static readonly DateTime SentinelExpiresUtc = new(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc);
    private static readonly ConditionalWeakTable<DbTransaction, ConcurrentDictionary<string, byte>> VerifiedSeatTx = new();

    private readonly string _connectionString;
    private readonly string _schema;
    private readonly string _erasuresTable, _ownersTable, _instancesTable, _bookmarksTable;
    private readonly string _bookmarkQueueItemsTable, _inboxMessagesTable, _activityRecordsTable, _executionLogsTable, _claimsTable;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private volatile bool _initialized;
    private volatile string? _failureReason;

    public PostgresSeatErasureStore(string connectionString, string schema = DefaultSchema, TimeProvider? time = null)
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
    }

    public string Schema => _schema;
    public bool IsReady => _initialized;
    public string? FailureReason => _failureReason;

    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        if (_initialized) return;
        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);

            if (await TablesReadyAsync(conn, ct).ConfigureAwait(false))
            {
                await VerifyWriteAccessAsync(conn, ct).ConfigureAwait(false);
                _failureReason = null;
                _initialized = true;
                return;
            }

            var lockKey = PostgresAdvisoryDistributedLockProvider.ComputeAdvisoryKey($"{SchemaLockName}:{_schema}");
            await ExecAsync(conn, null, "SELECT pg_advisory_lock(@k)", ct, ("k", lockKey)).ConfigureAwait(false);
            try
            {
                if (!await TablesReadyAsync(conn, ct).ConfigureAwait(false))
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
                            erased_at   TIMESTAMPTZ,
                            reported_at TIMESTAMPTZ
                        );
                        CREATE INDEX IF NOT EXISTS idx_{OwnersTableName}_seat_hash ON {_ownersTable} (seat_hash);
                        CREATE INDEX IF NOT EXISTS idx_{OwnersTableName}_erased_at ON {_ownersTable} (erased_at) WHERE erased_at IS NOT NULL;
                        """, ct).ConfigureAwait(false);
                }

                await VerifyWriteAccessAsync(conn, ct).ConfigureAwait(false);
                _failureReason = null;
                _initialized = true;
            }
            finally
            {
                try { if (conn.State == ConnectionState.Open) await ExecAsync(conn, null, "SELECT pg_advisory_unlock(@k)", CancellationToken.None, ("k", lockKey)).ConfigureAwait(false); }
                catch { }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _failureReason = "seat_erasure_store_failed";
            throw;
        }
        finally { _initGate.Release(); }
    }

    private async Task<bool> TablesReadyAsync(NpgsqlConnection conn, CancellationToken ct)
        => await ScalarAsync(conn, null, """
            SELECT (SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = @s AND table_name = @e
                    AND column_name IN ('entry_key', 'expires_at', 'updated_at')) = 3
               AND (SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = @s AND table_name = @o
                    AND column_name IN ('instance_id', 'root_id', 'pool', 'tenant_id', 'seat_id', 'seat_hash', 'created_at', 'erased_at', 'reported_at')) = 9;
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

    public async Task ReserveOwnerAsync(
        string instanceId, string rootId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        var seatHash = SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId);
        var lockKey = SeatErasureKeys.ComputeAdvisoryLockKey(pool, tenantId, seatId);
        var now = _time.GetUtcNow().UtcDateTime;

        await RunTimedTxAsync(timeout, ct, async (conn, tx, opCt) =>
        {
            await LockSharedAndCheckMarkAsync(conn, tx, lockKey, SeatErasureKeys.SeatMarkKey(seatHash), now, ClampMs(timeout), opCt).ConfigureAwait(false);
            await ExecAsync(conn, tx, $"""
                INSERT INTO {_ownersTable} (instance_id, root_id, pool, tenant_id, seat_id, seat_hash, created_at)
                VALUES (@id, @rootId, @pool, @tenant, @seat, @hash, @now)
                ON CONFLICT (instance_id) DO NOTHING;
                """, opCt,
                ("id", instanceId), ("rootId", rootId), ("pool", pool), ("tenant", tenantId), ("seat", seatId), ("hash", seatHash), ("now", now))
                .ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    public async Task VerifySeatWriteInTransactionAsync(
        DbConnection? connection, DbTransaction? transaction, SeatWriteLease lease, CancellationToken ct)
    {
        if (connection is not NpgsqlConnection npgsqlConn || transaction is not NpgsqlTransaction npgsqlTx) return;
        var verified = VerifiedSeatTx.GetOrCreateValue(transaction);
        if (!verified.TryAdd(lease.SeatHash, 0)) return;
        try
        {
            await LockSharedAndCheckMarkAsync(
                npgsqlConn, npgsqlTx, lease.AdvisoryLockKey, SeatErasureKeys.SeatMarkKey(lease.SeatHash),
                _time.GetUtcNow().UtcDateTime, ClampMs(lease.LockTimeout), ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == "55P03")
        {
            verified.TryRemove(lease.SeatHash, out _);
            throw new SeatBusyException("Timed out waiting for shared seat transaction lock.", ex);
        }
        catch { verified.TryRemove(lease.SeatHash, out _); throw; }
    }

    private async Task LockSharedAndCheckMarkAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, long lockKey, string markKey, DateTime nowUtc, int lockTimeoutMs, CancellationToken ct)
    {
        await ExecAsync(conn, tx, $"SET LOCAL lock_timeout = '{lockTimeoutMs}ms'; SELECT pg_advisory_xact_lock_shared(@k);", ct, ("k", lockKey))
            .ConfigureAwait(false);
        if (await ScalarAsync(conn, tx, $"SELECT EXISTS (SELECT 1 FROM {_erasuresTable} WHERE entry_key = @k AND expires_at > @now);", ct,
                ("k", markKey), ("now", nowUtc)).ConfigureAwait(false) is true)
            throw new SeatErasedException("Seat erasure mark is active.");
    }

    public Task<string?> TryGetRootIdAsync(string instanceId, CancellationToken ct)
        => WithConnAsync(async conn =>
            await ScalarAsync(conn, null, $"SELECT root_id FROM {_ownersTable} WHERE instance_id = @id;", ct, ("id", instanceId)).ConfigureAwait(false)
                is string s && s.Length > 0 ? s : null, ct);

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
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        var lockKey = SeatErasureKeys.ComputeAdvisoryLockKey(pool, tenantId, seatId);
        await RunTimedTxAsync(timeout, ct, (conn, tx, opCt) =>
            ExecAsync(conn, tx, $"SET LOCAL lock_timeout = '{ClampMs(timeout)}ms'; SELECT pg_advisory_xact_lock(@k);", opCt, ("k", lockKey)))
            .ConfigureAwait(false);
    }

    public Task<IReadOnlyList<string>> ListSeatInstanceIdsAsync(string pool, string tenantId, string seatId, CancellationToken ct)
        => WithConnAsync<IReadOnlyList<string>>(async conn =>
        {
            await using var cmd = BuildCmd(conn, null,
                $"SELECT instance_id FROM {_ownersTable} WHERE seat_hash = @h ORDER BY instance_id;",
                ("h", SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId)));
            var ids = new List<string>();
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) ids.Add(r.GetString(0));
            return ids;
        }, ct);

    /// <summary>
    /// Single shared delete path for seat erasure, post-grace cleanup, retention, and half-started
    /// child cleanup. Removes all per-instance Elsa tables and claim inputs first, then deletes
    /// owner rows last when <paramref name="deleteOwnerRows"/> is true.
    /// </summary>
    public async Task<long> DeleteInstancesByIdsAsync(
        IReadOnlyCollection<string> instanceIds, bool bumpClaims, bool deleteOwnerRows,
        CancellationToken ct, IServiceProvider? services = null)
    {
        if (instanceIds.Count == 0) return 0;
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        var ids = instanceIds.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var leases = WorkflowRunClaimContext.CurrentLeases;

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            if (bumpClaims)
            {
                await ExecAsync(conn, tx, $"""
                    WITH locked AS (SELECT instance_id FROM {_claimsTable} WHERE instance_id = ANY(@ids) ORDER BY instance_id FOR UPDATE)
                    UPDATE {_claimsTable} c SET generation = c.generation + 1, claimed_bookmark_id = NULL, claimed_input_json = NULL, updated_at = NOW()
                    FROM locked WHERE c.instance_id = locked.instance_id;
                    """, ct, ("ids", ids)).ConfigureAwait(false);
            }
            else if (leases.Count > 0)
            {
                await PostgresRunClaimFence.VerifyInTransactionAsync(conn, tx, leases, ct).ConfigureAwait(false);
            }

            await ExecAsync(conn, tx, $"""DELETE FROM {_bookmarksTable} WHERE "WorkflowInstanceId" = ANY(@ids);""", ct, ("ids", ids)).ConfigureAwait(false);
            await ExecAsync(conn, tx, $"""DELETE FROM {_bookmarkQueueItemsTable} WHERE "WorkflowInstanceId" = ANY(@ids);""", ct, ("ids", ids)).ConfigureAwait(false);
            await ExecAsync(conn, tx, $"""DELETE FROM {_inboxMessagesTable} WHERE "WorkflowInstanceId" = ANY(@ids);""", ct, ("ids", ids)).ConfigureAwait(false);
            await ExecAsync(conn, tx, $"""DELETE FROM {_activityRecordsTable} WHERE "WorkflowInstanceId" = ANY(@ids);""", ct, ("ids", ids)).ConfigureAwait(false);
            await ExecAsync(conn, tx, $"""DELETE FROM {_executionLogsTable} WHERE "WorkflowInstanceId" = ANY(@ids);""", ct, ("ids", ids)).ConfigureAwait(false);
            var deleted = await ExecAsync(conn, tx, $"""DELETE FROM {_instancesTable} WHERE "Id" = ANY(@ids);""", ct, ("ids", ids)).ConfigureAwait(false);

            if (!bumpClaims)
            {
                await ExecAsync(conn, tx, $"""
                    UPDATE {_claimsTable} SET claimed_bookmark_id = NULL, claimed_input_json = NULL, updated_at = NOW()
                    WHERE instance_id = ANY(@ids) AND (claimed_bookmark_id IS NOT NULL OR claimed_input_json IS NOT NULL);
                    """, ct, ("ids", ids)).ConfigureAwait(false);
            }

            if (deleteOwnerRows)
                await ExecAsync(conn, tx, $"DELETE FROM {_ownersTable} WHERE instance_id = ANY(@ids);", ct, ("ids", ids)).ConfigureAwait(false);

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return deleted;
        }
        catch { try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { } throw; }
    }

    public Task<bool> AnyInstanceRowsExistAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct, IServiceProvider? services = null)
        => instanceIds.Count == 0 ? Task.FromResult(false) : WithConnAsync(async conn => await ScalarAsync(conn, null, $"""
            SELECT EXISTS (SELECT 1 FROM {_instancesTable} WHERE "Id" = ANY(@ids))
                OR EXISTS (SELECT 1 FROM {_bookmarksTable} WHERE "WorkflowInstanceId" = ANY(@ids))
                OR EXISTS (SELECT 1 FROM {_bookmarkQueueItemsTable} WHERE "WorkflowInstanceId" = ANY(@ids))
                OR EXISTS (SELECT 1 FROM {_inboxMessagesTable} WHERE "WorkflowInstanceId" = ANY(@ids))
                OR EXISTS (SELECT 1 FROM {_activityRecordsTable} WHERE "WorkflowInstanceId" = ANY(@ids))
                OR EXISTS (SELECT 1 FROM {_executionLogsTable} WHERE "WorkflowInstanceId" = ANY(@ids));
            """, ct, ("ids", instanceIds.ToArray())).ConfigureAwait(false) is true, ct);

    public Task MarkOwnersErasedAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
        => instanceIds.Count == 0 ? Task.CompletedTask : WithConnAsync(conn => ExecAsync(conn, null,
            $"UPDATE {_ownersTable} SET tenant_id = NULL, seat_id = NULL, erased_at = COALESCE(erased_at, @now) WHERE instance_id = ANY(@ids);",
            ct, ("ids", instanceIds.ToArray()), ("now", _time.GetUtcNow().UtcDateTime)), ct);

    public Task<IReadOnlyList<string>> ListErasedOwnerIdsBeforeAsync(DateTimeOffset erasedBefore, int limit, CancellationToken ct)
        => WithConnAsync<IReadOnlyList<string>>(async conn =>
        {
            await using var cmd = BuildCmd(conn, null,
                $"SELECT instance_id FROM {_ownersTable} WHERE erased_at IS NOT NULL AND erased_at <= @c ORDER BY erased_at, instance_id LIMIT @l;",
                ("c", erasedBefore.UtcDateTime), ("l", limit));
            var ids = new List<string>();
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) ids.Add(r.GetString(0));
            return ids;
        }, ct);

    public Task<int> PruneExpiredMarksAsync(CancellationToken ct)
        => WithConnAsync(async conn => (int)await ExecAsync(conn, null,
            $"DELETE FROM {_erasuresTable} WHERE expires_at <= @now;", ct, ("now", _time.GetUtcNow().UtcDateTime)).ConfigureAwait(false), ct);

    public Task<bool> IsOwnerBackfillDoneAsync(string pool, CancellationToken ct)
        => WithConnAsync(async conn => await ScalarAsync(conn, null,
            $"SELECT EXISTS (SELECT 1 FROM {_erasuresTable} WHERE entry_key = @k);", ct, ("k", SeatErasureKeys.BackfillDoneKey(pool)))
            .ConfigureAwait(false) is true, ct);

    public Task MarkOwnerBackfillDoneAsync(string pool, CancellationToken ct)
        => WithConnAsync(conn => ExecAsync(conn, null, $"""
            INSERT INTO {_erasuresTable} (entry_key, expires_at, updated_at) VALUES (@k, @f, @now)
            ON CONFLICT (entry_key) DO UPDATE SET updated_at = @now;
            """, ct, ("k", SeatErasureKeys.BackfillDoneKey(pool)), ("f", SentinelExpiresUtc), ("now", _time.GetUtcNow().UtcDateTime)), ct);

    public Task<IReadOnlyList<UnownedInstanceRow>> ListUnownedInstancesBatchAsync(
        string? afterId, int limit, CancellationToken ct, IServiceProvider? services = null)
        => WithConnAsync<IReadOnlyList<UnownedInstanceRow>>(async conn =>
        {
            await using var cmd = new NpgsqlCommand($"""
                SELECT w."Id", w."DefinitionId", w."ParentWorkflowInstanceId"
                FROM {_instancesTable} w
                WHERE NOT EXISTS (SELECT 1 FROM {_ownersTable} o WHERE o.instance_id = w."Id")
                  AND (@afterId IS NULL OR w."Id" > @afterId)
                ORDER BY w."Id" LIMIT @lim;
                """, conn);
            cmd.Parameters.Add(new NpgsqlParameter("afterId", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)afterId ?? DBNull.Value });
            cmd.Parameters.AddWithValue("lim", limit);
            var rows = new List<UnownedInstanceRow>();
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                rows.Add(new UnownedInstanceRow(r.GetString(0), r.IsDBNull(1) ? string.Empty : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2)));
            return rows;
        }, ct);

    public Task BackfillOwnerRowAsync(string instanceId, string rootId, string pool, string tenantId, string seatId, CancellationToken ct)
        => WithConnAsync(conn => ExecAsync(conn, null, $"""
            INSERT INTO {_ownersTable} (instance_id, root_id, pool, tenant_id, seat_id, seat_hash, created_at)
            VALUES (@id, @r, @p, @t, @s, @h, @now) ON CONFLICT (instance_id) DO NOTHING;
            """, ct, ("id", instanceId), ("r", rootId), ("p", pool), ("t", tenantId), ("s", seatId),
            ("h", SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId)), ("now", _time.GetUtcNow().UtcDateTime)), ct);

    public Task<bool> RecordUnknownOwnerOnceAsync(string instanceId, string pool, CancellationToken ct)
        => WithConnAsync(async conn => await ScalarAsync(conn, null, $"""
            INSERT INTO {_ownersTable} (instance_id, root_id, pool, tenant_id, seat_id, seat_hash, created_at, erased_at, reported_at)
            VALUES (@id, @id, @p, NULL, NULL, '', @now, NULL, @now)
            ON CONFLICT (instance_id) DO NOTHING RETURNING instance_id;
            """, ct, ("id", instanceId), ("p", pool), ("now", _time.GetUtcNow().UtcDateTime)).ConfigureAwait(false) is string, ct);

    public Task<bool> HasUnresolvedUnknownOwnersAsync(string pool, CancellationToken ct, IServiceProvider? services = null)
        => WithConnAsync(async conn => await ScalarAsync(conn, null, $"""
            SELECT EXISTS (SELECT 1 FROM {_ownersTable} o INNER JOIN {_instancesTable} w ON w."Id" = o.instance_id
                WHERE o.pool = @p AND o.reported_at IS NOT NULL AND o.erased_at IS NULL AND o.seat_hash = '');
            """, ct, ("p", pool)).ConfigureAwait(false) is true, ct);

    public Task<int> PruneResolvedUnknownOwnersAsync(string pool, CancellationToken ct, IServiceProvider? services = null)
        => WithConnAsync(async conn => (int)await ExecAsync(conn, null, $"""
            DELETE FROM {_ownersTable} o WHERE o.pool = @p AND o.reported_at IS NOT NULL AND o.erased_at IS NULL AND o.seat_hash = ''
              AND NOT EXISTS (SELECT 1 FROM {_instancesTable} w WHERE w."Id" = o.instance_id);
            """, ct, ("p", pool)).ConfigureAwait(false), ct);

    private static int ClampMs(TimeSpan timeout) => Math.Clamp((int)Math.Ceiling(timeout.TotalMilliseconds), 50, 12_000);

    private async Task<T> WithConnAsync<T>(Func<NpgsqlConnection, Task<T>> work, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        return await work(conn).ConfigureAwait(false);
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

        await using var tx = await conn.BeginTransactionAsync(opCt).ConfigureAwait(false);
        try
        {
            await work(conn, tx, opCt).ConfigureAwait(false);
            await tx.CommitAsync(opCt).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == "55P03")
        {
            try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            throw new SeatBusyException("Timed out waiting for PostgreSQL transaction lock.", ex);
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
