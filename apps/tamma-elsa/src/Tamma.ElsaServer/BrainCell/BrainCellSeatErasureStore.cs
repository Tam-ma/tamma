using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Npgsql;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Thrown inside a database save transaction when an in-flight start's seat has an active erasure
/// mark or its shared seat lock was lost before commit.
/// </summary>
public sealed class SeatErasedException : Exception
{
    public bool LockLost { get; }

    public SeatErasedException(string message, bool lockLost = false) : base(message)
        => LockLost = lockLost;
}

/// <summary>Held shared or exclusive per-seat lock.</summary>
public interface ISeatLockHandle : IAsyncDisposable
{
    /// <summary>Stable SHA-256 hex digest of <c>(pool, tenantId, seatId)</c>.</summary>
    string SeatHash { get; }

    /// <summary>Signalled if the underlying lock session breaks before disposal.</summary>
    CancellationToken HandleLostToken { get; }
}

/// <summary>Ambient lease linking an in-flight <c>StartAsync</c> to its EF Core save transactions.</summary>
public sealed record SeatStartLease(
    string SeatHash,
    ISeatErasureStore Store,
    CancellationToken LostToken);

/// <summary>Ambient <see cref="AsyncLocal{T}"/> scope for an active <c>StartAsync</c> seat lease.</summary>
public static class SeatStartContext
{
    private static readonly AsyncLocal<SeatStartLease?> Active = new();

    public static SeatStartLease? Current => Active.Value;

    public static IDisposable Push(SeatStartLease lease)
    {
        var previous = Active.Value;
        Active.Value = lease;
        return new Scope(previous);
    }

    private sealed class Scope(SeatStartLease? previous) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Active.Value = previous;
        }
    }
}

/// <summary>
/// OpenTelemetry metrics for seat erasure handling.
/// </summary>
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
            unit: "{instance}",
            description: "Unreadable workflow instances without known ownership encountered during seat erasure.");
    }

    public long UnreadableUnknownOwnerCount => Volatile.Read(ref _unreadableUnknownOwnerCount);

    public void RecordUnreadableUnknownOwner()
    {
        Interlocked.Increment(ref _unreadableUnknownOwnerCount);
        _unreadableUnknownOwner.Add(1);
    }

    public void Dispose() => _meter.Dispose();
}

/// <summary>
/// Coordinates per-seat shared/exclusive locking, short-lived hashed erasure marks, durable
/// unreadable-instance retry counters, and low-level instance tree helpers for
/// <see cref="BrainCellSeatEraser"/> and <see cref="ElsaBrainCellBridgeService.StartAsync"/>.
/// </summary>
public interface ISeatErasureStore
{
    bool IsReady { get; }
    string? FailureReason { get; }

    Task EnsureSchemaAsync(CancellationToken ct = default);

    Task<ISeatLockHandle?> TryAcquireSharedSeatLockAsync(
        string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct);

    Task<ISeatLockHandle?> TryAcquireExclusiveSeatLockAsync(
        string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct);

    Task MarkSeatErasedAsync(
        string pool, string tenantId, string seatId, TimeSpan grace, CancellationToken ct);

    Task<bool> IsSeatErasedAsync(
        string pool, string tenantId, string seatId, CancellationToken ct);

    Task VerifyStartNotErasedInTransactionAsync(
        DbConnection? conn, DbTransaction? tx, string seatHash, CancellationToken ct);

    Task<int> PruneExpiredAsync(CancellationToken ct);

    Task<int> IncrementUnreadableAttemptAsync(string instanceId, CancellationToken ct);

    Task ClearUnreadableAttemptsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct);

    Task<string?> TryGetParentInstanceIdAsync(string instanceId, CancellationToken ct);

    Task<IReadOnlyList<string>> GetChildInstanceIdsAsync(string parentInstanceId, CancellationToken ct);

    Task<long> ForceDeleteInstanceRowsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct);
}

internal static class SeatErasureKeys
{
    public const string SeatEntryPrefix = "seat:";
    public const string UnreadableEntryPrefix = "unreadable:";

    public static string ComputeSeatHash(string pool, string tenantId, string seatId)
    {
        var payload = $"{pool}\0{tenantId}\0{seatId}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    public static string SeatEntryKey(string seatHash) => SeatEntryPrefix + seatHash;

    public static string UnreadableEntryKey(string instanceId) => UnreadableEntryPrefix + instanceId;

    public static long ComputeAdvisoryLockKey(string pool, string tenantId, string seatId)
        => PostgresAdvisoryDistributedLockProvider.ComputeAdvisoryKey(
            $"tamma:brain-cell:seat:{ComputeSeatHash(pool, tenantId, seatId)}");
}

/// <summary>
/// In-memory <see cref="ISeatErasureStore"/> for unit tests without PostgreSQL.
/// </summary>
public sealed class InMemorySeatErasureStore : ISeatErasureStore
{
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, AsyncReaderWriterSeatLock> _locks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _erasedMarks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _unreadableAttempts = new(StringComparer.Ordinal);

    public InMemorySeatErasureStore(TimeProvider? time = null)
        => _time = time ?? TimeProvider.System;

    public bool IsReady => true;
    public string? FailureReason => null;

    public Task EnsureSchemaAsync(CancellationToken ct = default) => Task.CompletedTask;

    public async Task<ISeatLockHandle?> TryAcquireSharedSeatLockAsync(
        string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct)
    {
        var seatHash = SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId);
        var rw = _locks.GetOrAdd(seatHash, static _ => new AsyncReaderWriterSeatLock());
        if (!await rw.TryEnterReadAsync(timeout, ct).ConfigureAwait(false))
            return null;
        return new InMemoryLockHandle(seatHash, rw, exclusive: false);
    }

    public async Task<ISeatLockHandle?> TryAcquireExclusiveSeatLockAsync(
        string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct)
    {
        var seatHash = SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId);
        var rw = _locks.GetOrAdd(seatHash, static _ => new AsyncReaderWriterSeatLock());
        if (!await rw.TryEnterWriteAsync(timeout, ct).ConfigureAwait(false))
            return null;
        return new InMemoryLockHandle(seatHash, rw, exclusive: true);
    }

    public Task MarkSeatErasedAsync(
        string pool, string tenantId, string seatId, TimeSpan grace, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var seatHash = SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId);
        var expiresAt = _time.GetUtcNow() + grace;
        _erasedMarks.AddOrUpdate(seatHash, expiresAt, (_, cur) => cur > expiresAt ? cur : expiresAt);
        PruneExpiredInternal();
        return Task.CompletedTask;
    }

    public Task<bool> IsSeatErasedAsync(
        string pool, string tenantId, string seatId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var seatHash = SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId);
        return Task.FromResult(IsSeatHashErased(seatHash));
    }

    public Task VerifyStartNotErasedInTransactionAsync(
        DbConnection? conn, DbTransaction? tx, string seatHash, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (IsSeatHashErased(seatHash))
            throw new SeatErasedException("Seat erasure mark is active for this start.");
        return Task.CompletedTask;
    }

    internal bool IsSeatHashErased(string seatHash)
    {
        if (!_erasedMarks.TryGetValue(seatHash, out var expiresAt))
            return false;
        if (expiresAt > _time.GetUtcNow())
            return true;
        _erasedMarks.TryRemove(new KeyValuePair<string, DateTimeOffset>(seatHash, expiresAt));
        return false;
    }

    public Task<int> PruneExpiredAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(PruneExpiredInternal());
    }

    private int PruneExpiredInternal()
    {
        var now = _time.GetUtcNow();
        var removed = 0;
        foreach (var kv in _erasedMarks)
        {
            if (kv.Value <= now && _erasedMarks.TryRemove(kv))
                removed++;
        }
        return removed;
    }

    public Task<int> IncrementUnreadableAttemptAsync(string instanceId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var next = _unreadableAttempts.AddOrUpdate(instanceId, 1, (_, c) => c + 1);
        return Task.FromResult(next);
    }

    public Task ClearUnreadableAttemptsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var id in instanceIds)
            _unreadableAttempts.TryRemove(id, out _);
        return Task.CompletedTask;
    }

    public Task<string?> TryGetParentInstanceIdAsync(string instanceId, CancellationToken ct)
        => Task.FromResult<string?>(null);

    public Task<IReadOnlyList<string>> GetChildInstanceIdsAsync(string parentInstanceId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

    public Task<long> ForceDeleteInstanceRowsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
        => Task.FromResult(0L);

    private sealed class InMemoryLockHandle(string seatHash, AsyncReaderWriterSeatLock rw, bool exclusive) : ISeatLockHandle
    {
        private int _disposed;
        public string SeatHash => seatHash;
        public CancellationToken HandleLostToken => CancellationToken.None;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                if (exclusive) rw.ExitWrite();
                else rw.ExitRead();
            }
            return ValueTask.CompletedTask;
        }
    }

    private sealed class AsyncReaderWriterSeatLock
    {
        private readonly object _gate = new();
        private int _activeReaders;
        private bool _writerActive;
        private readonly Queue<Waiter> _waitingWriters = new();
        private readonly Queue<Waiter> _waitingReaders = new();

        private sealed class Waiter
        {
            public readonly TaskCompletionSource<bool> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool Cancelled;
        }

        public async Task<bool> TryEnterReadAsync(TimeSpan timeout, CancellationToken ct)
        {
            Waiter? waiter;
            lock (_gate)
            {
                if (!_writerActive && !HasLiveWaiter(_waitingWriters))
                {
                    _activeReaders++;
                    return true;
                }
                if (timeout <= TimeSpan.Zero)
                    return false;
                waiter = new Waiter();
                _waitingReaders.Enqueue(waiter);
            }
            return await WaitAsync(waiter, timeout, ct, isWriter: false).ConfigureAwait(false);
        }

        public async Task<bool> TryEnterWriteAsync(TimeSpan timeout, CancellationToken ct)
        {
            Waiter? waiter;
            lock (_gate)
            {
                if (!_writerActive && _activeReaders == 0)
                {
                    _writerActive = true;
                    return true;
                }
                if (timeout <= TimeSpan.Zero)
                    return false;
                waiter = new Waiter();
                _waitingWriters.Enqueue(waiter);
            }
            return await WaitAsync(waiter, timeout, ct, isWriter: true).ConfigureAwait(false);
        }

        private async Task<bool> WaitAsync(Waiter waiter, TimeSpan timeout, CancellationToken ct, bool isWriter)
        {
            using var timeoutCts = timeout == Timeout.InfiniteTimeSpan
                ? null
                : new CancellationTokenSource(timeout);
            using var linked = timeoutCts is not null
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token)
                : null;
            var waitToken = linked?.Token ?? ct;

            using var reg = waitToken.Register(static state =>
            {
                var (self, w) = ((AsyncReaderWriterSeatLock, Waiter))state!;
                var cancel = false;
                lock (self._gate)
                {
                    if (!w.Tcs.Task.IsCompleted)
                    {
                        w.Cancelled = true;
                        cancel = true;
                    }
                }
                if (cancel)
                    w.Tcs.TrySetResult(false);
            }, (this, waiter));

            var acquired = await waiter.Tcs.Task.ConfigureAwait(false);
            if (!acquired && ct.IsCancellationRequested)
                ct.ThrowIfCancellationRequested();
            if (!acquired && isWriter)
            {
                lock (_gate) { DrainNextLocked(); }
            }
            return acquired;
        }

        public void ExitRead()
        {
            List<Waiter>? toWake = null;
            lock (_gate)
            {
                if (_activeReaders > 0) _activeReaders--;
                if (_activeReaders == 0)
                    toWake = DrainNextLocked();
            }
            Wake(toWake);
        }

        public void ExitWrite()
        {
            List<Waiter>? toWake;
            lock (_gate)
            {
                _writerActive = false;
                toWake = DrainNextLocked();
            }
            Wake(toWake);
        }

        private static bool HasLiveWaiter(Queue<Waiter> queue)
        {
            while (queue.Count > 0 && queue.Peek().Cancelled)
                queue.Dequeue();
            return queue.Count > 0;
        }

        private List<Waiter>? DrainNextLocked()
        {
            if (_writerActive) return null;
            if (_activeReaders == 0)
            {
                while (_waitingWriters.Count > 0)
                {
                    var w = _waitingWriters.Dequeue();
                    if (w.Cancelled) continue;
                    _writerActive = true;
                    return [w];
                }
            }
            if (!HasLiveWaiter(_waitingWriters))
            {
                List<Waiter>? readers = null;
                while (_waitingReaders.Count > 0)
                {
                    var r = _waitingReaders.Dequeue();
                    if (r.Cancelled) continue;
                    _activeReaders++;
                    readers ??= [];
                    readers.Add(r);
                }
                return readers;
            }
            return null;
        }

        private static void Wake(List<Waiter>? waiters)
        {
            if (waiters is null) return;
            foreach (var w in waiters)
                w.Tcs.TrySetResult(true);
        }
    }
}

/// <summary>
/// Cross-process PostgreSQL implementation of <see cref="ISeatErasureStore"/>.
/// Uses PostgreSQL session advisory locks (shared for <c>StartAsync</c>, exclusive for
/// <c>EraseAsync</c>) on the dedicated <c>tamma-locks</c> pool and persists hashed erasure marks
/// and unreadable-instance attempt counters in <c>"Elsa"."tamma_brain_seat_erasures"</c>.
/// </summary>
public sealed class PostgresSeatErasureStore : ISeatErasureStore
{
    public const string DefaultSchema = "Elsa";
    public const string TableName = "tamma_brain_seat_erasures";
    public const string SchemaLockName = "tamma:brain-cell:seat-erasure-schema";

    private static readonly TimeSpan UnreadableCounterRetention = TimeSpan.FromDays(7);
    private static readonly Regex SafeIdentifier = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    private readonly string _connectionString;
    private readonly string _lockConnectionString;
    private readonly string _schema;
    private readonly string _qualifiedTable;
    private readonly string _instancesTable;
    private readonly string _bookmarksTable;
    private readonly string _bookmarkQueueItemsTable;
    private readonly string _inboxMessagesTable;
    private readonly string _activityRecordsTable;
    private readonly string _executionLogsTable;
    private readonly string _claimsTable;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private volatile bool _initialized;
    private volatile string? _failureReason;

    public PostgresSeatErasureStore(
        string connectionString,
        string schema = DefaultSchema,
        int? maxLockPoolSize = null,
        TimeProvider? time = null)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("Connection string is required.", nameof(connectionString));
        if (string.IsNullOrWhiteSpace(schema) || !SafeIdentifier.IsMatch(schema))
            throw new ArgumentException("Schema must be a valid SQL identifier.", nameof(schema));

        _connectionString = connectionString;
        _lockConnectionString = PostgresAdvisoryDistributedLockProvider.BuildLockConnectionString(
            connectionString, maxLockPoolSize);
        _schema = schema;
        _qualifiedTable = $"\"{schema}\".\"{TableName}\"";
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

            // Check first without DDL so a role with SELECT/INSERT/UPDATE/DELETE only succeeds
            // once the table already exists.
            if (await TableReadyAsync(conn, ct).ConfigureAwait(false))
            {
                await VerifyWriteAccessAsync(conn, ct).ConfigureAwait(false);
                _failureReason = null;
                _initialized = true;
                return;
            }

            // Serialize creation across cells booting together against the same database.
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
                    return;
                }

                if (!await SchemaExistsAsync(conn, ct).ConfigureAwait(false))
                {
                    await using var createSchema = new NpgsqlCommand($"CREATE SCHEMA \"{_schema}\";", conn);
                    await createSchema.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await using var createTable = new NpgsqlCommand($"""
                    CREATE TABLE {_qualifiedTable} (
                        entry_key   TEXT PRIMARY KEY,
                        expires_at  TIMESTAMPTZ NOT NULL,
                        attempts    INTEGER NOT NULL DEFAULT 0,
                        updated_at  TIMESTAMPTZ NOT NULL DEFAULT NOW()
                    );
                    CREATE INDEX idx_{TableName}_expires_at
                        ON {_qualifiedTable} (expires_at);
                    """, conn);
                await createTable.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                await VerifyWriteAccessAsync(conn, ct).ConfigureAwait(false);
                _failureReason = null;
                _initialized = true;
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
            _failureReason = "seat_erasure_store_failed";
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
                INSERT INTO {_qualifiedTable} (entry_key, expires_at, attempts, updated_at)
                VALUES ('__tamma_seat_probe__', NOW() + INTERVAL '1 minute', 0, NOW())
                ON CONFLICT (entry_key) DO UPDATE
                SET attempts = {_qualifiedTable}.attempts + 1,
                    expires_at = EXCLUDED.expires_at,
                    updated_at = NOW();
                DELETE FROM {_qualifiedTable} WHERE entry_key = '__tamma_seat_probe__';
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

    private async Task<bool> TableReadyAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT COUNT(*) = 4
            FROM information_schema.columns
            WHERE table_schema = @schema
              AND table_name = @table
              AND column_name IN ('entry_key', 'expires_at', 'attempts', 'updated_at');
            """, conn);
        cmd.Parameters.AddWithValue("schema", _schema);
        cmd.Parameters.AddWithValue("table", TableName);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }

    public Task<ISeatLockHandle?> TryAcquireSharedSeatLockAsync(
        string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct)
        => TryAcquireSeatLockAsync(pool, tenantId, seatId, exclusive: false, timeout, ct);

    public Task<ISeatLockHandle?> TryAcquireExclusiveSeatLockAsync(
        string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct)
        => TryAcquireSeatLockAsync(pool, tenantId, seatId, exclusive: true, timeout, ct);

    private async Task<ISeatLockHandle?> TryAcquireSeatLockAsync(
        string pool, string tenantId, string seatId, bool exclusive, TimeSpan timeout, CancellationToken ct)
    {
        var seatHash = SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId);
        var key = SeatErasureKeys.ComputeAdvisoryLockKey(pool, tenantId, seatId);
        var trySql = exclusive ? "SELECT pg_try_advisory_lock(@k)" : "SELECT pg_try_advisory_lock_shared(@k)";

        var conn = new NpgsqlConnection(_lockConnectionString);
        try
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
            var deadline = timeout == Timeout.InfiniteTimeSpan
                ? DateTime.MaxValue
                : DateTime.UtcNow + (timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout);

            while (true)
            {
                await using (var cmd = new NpgsqlCommand(trySql, conn))
                {
                    cmd.Parameters.AddWithValue("k", key);
                    var acquired = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                    if (acquired is true)
                        return new PostgresSeatLockHandle(conn, key, seatHash, exclusive, _lockConnectionString);
                }

                if (DateTime.UtcNow >= deadline)
                {
                    await conn.DisposeAsync().ConfigureAwait(false);
                    return null;
                }

                var remaining = deadline - DateTime.UtcNow;
                var delay = remaining < TimeSpan.FromMilliseconds(50)
                    ? remaining
                    : TimeSpan.FromMilliseconds(50);
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task MarkSeatErasedAsync(
        string pool, string tenantId, string seatId, TimeSpan grace, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        var now = _time.GetUtcNow().UtcDateTime;
        var expiresAt = (_time.GetUtcNow() + grace).UtcDateTime;
        var entryKey = SeatErasureKeys.SeatEntryKey(SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId));

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand($"""
            INSERT INTO {_qualifiedTable} (entry_key, expires_at, attempts, updated_at)
            VALUES (@key, @expiresAt, 0, @now)
            ON CONFLICT (entry_key) DO UPDATE
            SET expires_at = GREATEST({_qualifiedTable}.expires_at, EXCLUDED.expires_at),
                updated_at = @now;
            DELETE FROM {_qualifiedTable}
            WHERE expires_at <= @now;
            """, conn);
        cmd.Parameters.AddWithValue("key", entryKey);
        cmd.Parameters.AddWithValue("expiresAt", expiresAt);
        cmd.Parameters.AddWithValue("now", now);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> IsSeatErasedAsync(
        string pool, string tenantId, string seatId, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        var entryKey = SeatErasureKeys.SeatEntryKey(SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId));
        var now = _time.GetUtcNow().UtcDateTime;

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand($"""
            SELECT expires_at
            FROM {_qualifiedTable}
            WHERE entry_key = @key;
            """, conn);
        cmd.Parameters.AddWithValue("key", entryKey);
        var raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (raw is null or DBNull) return false;
        var expiresAt = raw is DateTimeOffset dto ? dto.UtcDateTime : ((DateTime)raw).ToUniversalTime();
        if (expiresAt > now) return true;

        // Clean up the expired mark lazily so nothing lingers after grace expires.
        await using var del = new NpgsqlCommand($"""
            DELETE FROM {_qualifiedTable}
            WHERE entry_key = @key AND expires_at <= @now;
            """, conn);
        del.Parameters.AddWithValue("key", entryKey);
        del.Parameters.AddWithValue("now", now);
        await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return false;
    }

    public async Task VerifyStartNotErasedInTransactionAsync(
        DbConnection? conn, DbTransaction? tx, string seatHash, CancellationToken ct)
    {
        if (conn is not NpgsqlConnection npgsqlConn || tx is not NpgsqlTransaction npgsqlTx)
            return;
        var entryKey = SeatErasureKeys.SeatEntryKey(seatHash);
        var now = _time.GetUtcNow().UtcDateTime;
        await using var cmd = new NpgsqlCommand($"""
            SELECT EXISTS (
                SELECT 1
                FROM {_qualifiedTable}
                WHERE entry_key = @key AND expires_at > @now
            );
            """, npgsqlConn, npgsqlTx);
        cmd.Parameters.AddWithValue("key", entryKey);
        cmd.Parameters.AddWithValue("now", now);
        if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true)
            throw new SeatErasedException("Seat erasure mark is active for this start.");
    }

    public async Task<int> PruneExpiredAsync(CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        var now = _time.GetUtcNow().UtcDateTime;
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand($"""
            DELETE FROM {_qualifiedTable}
            WHERE expires_at <= @now;
            """, conn);
        cmd.Parameters.AddWithValue("now", now);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<int> IncrementUnreadableAttemptAsync(string instanceId, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        var now = _time.GetUtcNow().UtcDateTime;
        var expiresAt = (_time.GetUtcNow() + UnreadableCounterRetention).UtcDateTime;
        var entryKey = SeatErasureKeys.UnreadableEntryKey(instanceId);

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand($"""
            INSERT INTO {_qualifiedTable} (entry_key, expires_at, attempts, updated_at)
            VALUES (@key, @expiresAt, 1, @now)
            ON CONFLICT (entry_key) DO UPDATE
            SET attempts = {_qualifiedTable}.attempts + 1,
                expires_at = EXCLUDED.expires_at,
                updated_at = @now
            RETURNING attempts;
            """, conn);
        cmd.Parameters.AddWithValue("key", entryKey);
        cmd.Parameters.AddWithValue("expiresAt", expiresAt);
        cmd.Parameters.AddWithValue("now", now);
        var count = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(count);
    }

    public async Task ClearUnreadableAttemptsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
    {
        if (instanceIds.Count == 0) return;
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        var keys = instanceIds.Select(SeatErasureKeys.UnreadableEntryKey).ToArray();
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand($"""
            DELETE FROM {_qualifiedTable}
            WHERE entry_key = ANY(@keys);
            """, conn);
        cmd.Parameters.AddWithValue("keys", keys);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<string?> TryGetParentInstanceIdAsync(string instanceId, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand($"""
            SELECT "ParentWorkflowInstanceId"
            FROM {_instancesTable}
            WHERE "Id" = @id;
            """, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        var raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return raw is string s && !string.IsNullOrEmpty(s) ? s : null;
    }

    public async Task<IReadOnlyList<string>> GetChildInstanceIdsAsync(string parentInstanceId, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand($"""
            SELECT "Id"
            FROM {_instancesTable}
            WHERE "ParentWorkflowInstanceId" = @pid
            ORDER BY "Id";
            """, conn);
        cmd.Parameters.AddWithValue("pid", parentInstanceId);
        var ids = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (!reader.IsDBNull(0))
                ids.Add(reader.GetString(0));
        }
        return ids;
    }

    public async Task<long> ForceDeleteInstanceRowsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
    {
        if (instanceIds.Count == 0) return 0;
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        var ids = instanceIds.ToArray();
        var unreadableKeys = ids.Select(SeatErasureKeys.UnreadableEntryKey).ToArray();
        var leases = WorkflowRunClaimContext.CurrentLeases;

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            if (leases.Count > 0)
                await PostgresRunClaimFence.VerifyInTransactionAsync(conn, tx, leases, ct).ConfigureAwait(false);

            await ExecDeleteAsync(conn, tx, $"""DELETE FROM {_bookmarksTable} WHERE "WorkflowInstanceId" = ANY(@ids);""", ids, ct).ConfigureAwait(false);
            await ExecDeleteAsync(conn, tx, $"""DELETE FROM {_bookmarkQueueItemsTable} WHERE "WorkflowInstanceId" = ANY(@ids);""", ids, ct).ConfigureAwait(false);
            await ExecDeleteAsync(conn, tx, $"""DELETE FROM {_inboxMessagesTable} WHERE "WorkflowInstanceId" = ANY(@ids);""", ids, ct).ConfigureAwait(false);
            await ExecDeleteAsync(conn, tx, $"""DELETE FROM {_activityRecordsTable} WHERE "WorkflowInstanceId" = ANY(@ids);""", ids, ct).ConfigureAwait(false);
            await ExecDeleteAsync(conn, tx, $"""DELETE FROM {_executionLogsTable} WHERE "WorkflowInstanceId" = ANY(@ids);""", ids, ct).ConfigureAwait(false);
            var deleted = await ExecDeleteAsync(conn, tx, $"""DELETE FROM {_instancesTable} WHERE "Id" = ANY(@ids);""", ids, ct).ConfigureAwait(false);

            await using (var clearClaims = new NpgsqlCommand($"""
                UPDATE {_claimsTable}
                SET claimed_bookmark_id = NULL,
                    claimed_input_json  = NULL,
                    pool                = NULL,
                    tenant_id           = NULL,
                    seat_id             = NULL,
                    updated_at          = NOW()
                WHERE instance_id = ANY(@ids);
                """, conn, tx))
            {
                clearClaims.Parameters.AddWithValue("ids", ids);
                await clearClaims.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var clearAttempts = new NpgsqlCommand($"""
                DELETE FROM {_qualifiedTable}
                WHERE entry_key = ANY(@keys);
                """, conn, tx))
            {
                clearAttempts.Parameters.AddWithValue("keys", unreadableKeys);
                await clearAttempts.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return deleted;
        }
        catch
        {
            try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }
    }

    private static async Task<long> ExecDeleteAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string sql, string[] ids, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        cmd.Parameters.AddWithValue("ids", ids);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private sealed class PostgresSeatLockHandle : ISeatLockHandle
    {
        private readonly NpgsqlConnection _connection;
        private readonly long _key;
        private readonly string _seatHash;
        private readonly bool _exclusive;
        private readonly string _connectionString;
        private readonly int _backendPid;
        private readonly CancellationTokenSource _handleLostCts = new();
        private readonly CancellationTokenSource _watcherCts = new();
        private readonly Task _watcherTask;
        private int _disposed;

        public PostgresSeatLockHandle(
            NpgsqlConnection connection, long key, string seatHash, bool exclusive, string connectionString)
        {
            _connection = connection;
            _key = key;
            _seatHash = seatHash;
            _exclusive = exclusive;
            _connectionString = connectionString;
            _backendPid = connection.ProcessID;
            _connection.StateChange += OnConnectionStateChange;
            _watcherTask = WatchConnectionAsync();
        }

        public string SeatHash => _seatHash;
        public CancellationToken HandleLostToken => _handleLostCts.Token;

        private async Task WatchConnectionAsync()
        {
            try
            {
                while (!_watcherCts.IsCancellationRequested && _connection.State == ConnectionState.Open)
                    await _connection.WaitAsync(_watcherCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_watcherCts.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                // Backend terminated or socket broke: the advisory lock is gone.
            }

            if (Volatile.Read(ref _disposed) == 0)
            {
                try { _handleLostCts.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }

        private void OnConnectionStateChange(object sender, StateChangeEventArgs e)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (e.CurrentState is ConnectionState.Broken or ConnectionState.Closed)
            {
                try { _handleLostCts.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }

        private async Task<bool> StopWatcherAsync()
        {
            try { _watcherCts.Cancel(); } catch (ObjectDisposedException) { }
            try
            {
                await _watcherTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
            catch
            {
                return true;
            }
        }

        private async Task TerminateStaleBackendAsync()
        {
            if (_backendPid <= 0) return;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await using var killConn = new NpgsqlConnection(_connectionString);
                await killConn.OpenAsync(cts.Token).ConfigureAwait(false);
                await using var cmd = new NpgsqlCommand("SELECT pg_terminate_backend(@pid)", killConn) { CommandTimeout = 2 };
                cmd.Parameters.AddWithValue("pid", _backendPid);
                await cmd.ExecuteNonQueryAsync(cts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort: backend may already be gone.
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _connection.StateChange -= OnConnectionStateChange;
            var watcherStopped = await StopWatcherAsync().ConfigureAwait(false);
            var unlocked = false;
            try
            {
                if (watcherStopped && _connection.State == ConnectionState.Open)
                {
                    var unlockSql = _exclusive
                        ? "SELECT pg_advisory_unlock(@k)"
                        : "SELECT pg_advisory_unlock_shared(@k)";
                    await using var cmd = new NpgsqlCommand(unlockSql, _connection);
                    cmd.Parameters.AddWithValue("k", _key);
                    await cmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                    unlocked = true;
                }
            }
            catch
            {
                // Force-close the backend below if unlock failed.
            }
            finally
            {
                if (!unlocked)
                    await TerminateStaleBackendAsync().ConfigureAwait(false);
                try { await _connection.CloseAsync().ConfigureAwait(false); } catch { }
                await _connection.DisposeAsync().ConfigureAwait(false);
                _watcherCts.Dispose();
                _handleLostCts.Dispose();
            }
        }
    }
}
