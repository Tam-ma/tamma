using System.Collections.Concurrent;
using System.Data.Common;
using Npgsql;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>Lifecycle states of a durable start record.</summary>
public static class StartLedgerState
{
    public const string Creating = "creating";
    public const string Created = "created";
    public const string Ended = "ended";
}

/// <summary>
/// Permanent record of a brain-cell run start. Stores no request text, prompts, or raw device ids:
/// only the identity key, hashes/tags, instance id, first directive bookmark id, and lifecycle state.
/// Never deleted by clean-up, cancel, retention, or seat erasure.
/// </summary>
public sealed record StartLedgerRecord(
    string Pool,
    string TenantId,
    string RunId,
    string SeatId,
    string? StartHash,
    string? StartDevice,
    string InstanceId,
    string? FirstBookmarkId,
    string State,
    DateTimeOffset CreatedAt,
    string? DefinitionVersionId = null);

/// <summary>
/// Pool-wide durable start ledger shared by all cells on the same database.
/// </summary>
public interface IWorkflowStartLedger
{
    bool IsReady { get; }
    string? FailureReason { get; }
    Task EnsureSchemaAsync(CancellationToken ct = default);

    Task<StartLedgerRecord?> FindAsync(string pool, string tenantId, string runId, CancellationToken ct);

    /// <summary>
    /// Inserts a new record in state <see cref="StartLedgerState.Creating"/> when none exists for
    /// (<paramref name="pool"/>, <paramref name="tenantId"/>, <paramref name="runId"/>).
    /// Returns (<c>Record</c>, <c>Inserted: true</c>) if inserted by this call, or the existing record
    /// with <c>Inserted: false</c> if one already exists.
    /// </summary>
    Task<(StartLedgerRecord Record, bool Inserted)> TryCreateAsync(
        string pool,
        string tenantId,
        string runId,
        string seatId,
        string? startHash,
        string? startDevice,
        string instanceId,
        string? definitionVersionId,
        CancellationToken ct);

    /// <summary>
    /// Transitions a record from <see cref="StartLedgerState.Creating"/> to <see cref="StartLedgerState.Created"/>,
    /// storing <paramref name="instanceId"/> and <paramref name="firstBookmarkId"/>.
    /// Returns <c>true</c> only when this call performed the <c>creating -> created</c> transition.
    /// </summary>
    Task<bool> TryMarkCreatedAsync(
        string pool,
        string tenantId,
        string runId,
        string instanceId,
        string? firstBookmarkId,
        CancellationToken ct);

    /// <summary>Marks every record matching <paramref name="instanceId"/> as <see cref="StartLedgerState.Ended"/>.</summary>
    Task MarkEndedByInstanceIdAsync(string instanceId, CancellationToken ct);

    /// <summary>Marks every record matching any id in <paramref name="instanceIds"/> as <see cref="StartLedgerState.Ended"/>.</summary>
    Task MarkEndedByInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct);

    /// <summary>Marks the record for (<paramref name="pool"/>, <paramref name="tenantId"/>, <paramref name="runId"/>) as <see cref="StartLedgerState.Ended"/>.</summary>
    Task MarkEndedAsync(string pool, string tenantId, string runId, CancellationToken ct);

    /// <summary>
    /// Seat erasure: marks records matching <paramref name="instanceIds"/> as <see cref="StartLedgerState.Ended"/>
    /// and clears <c>seat_id</c> and <c>start_device</c>, keeping the record permanently.
    /// </summary>
    Task EraseSeatRecordsByInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct);

    /// <summary>
    /// Seat erasure: marks all remaining records owned by (<paramref name="pool"/>, <paramref name="tenantId"/>, <paramref name="seatId"/>)
    /// as <see cref="StartLedgerState.Ended"/> and clears <c>seat_id</c> and <c>start_device</c>.
    /// </summary>
    Task EraseSeatRecordsAsync(string pool, string tenantId, string seatId, CancellationToken ct);
}

/// <summary>In-memory <see cref="IWorkflowStartLedger"/> for unit and multi-cell in-process tests.</summary>
public sealed class InMemoryWorkflowStartLedger(TimeProvider? time = null) : IWorkflowStartLedger
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<(string Pool, string TenantId, string RunId), StartLedgerRecord> _records = new();
    private readonly object _sync = new();

    /// <summary>Optional test hook invoked right after a new <c>creating</c> record is persisted.</summary>
    public Action<StartLedgerRecord>? AfterCreating { get; set; }

    /// <summary>Optional test hook invoked right after a record transitions to <c>created</c>.</summary>
    public Action<StartLedgerRecord>? AfterCreated { get; set; }

    /// <summary>Optional test hook invoked before <see cref="MarkEndedByInstanceIdAsync"/> / <see cref="MarkEndedAsync"/>.</summary>
    public Action<string>? BeforeMarkEnded { get; set; }

    public bool IsReady => true;
    public string? FailureReason => null;
    public Task EnsureSchemaAsync(CancellationToken ct = default) => Task.CompletedTask;

    public IReadOnlyList<StartLedgerRecord> Snapshot() => _records.Values.ToList();

    public Task<StartLedgerRecord?> FindAsync(string pool, string tenantId, string runId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(_records.TryGetValue((pool, tenantId, runId), out var rec) ? rec : null);
    }

    public Task<(StartLedgerRecord Record, bool Inserted)> TryCreateAsync(
        string pool, string tenantId, string runId, string seatId,
        string? startHash, string? startDevice, string instanceId, string? definitionVersionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        StartLedgerRecord result;
        bool inserted;
        lock (_sync)
        {
            var key = (pool, tenantId, runId);
            if (_records.TryGetValue(key, out var existing))
            {
                return Task.FromResult((existing, false));
            }
            result = new StartLedgerRecord(
                pool, tenantId, runId, seatId, startHash, startDevice, instanceId,
                FirstBookmarkId: null, StartLedgerState.Creating, _time.GetUtcNow(), definitionVersionId);
            _records[key] = result;
            inserted = true;
        }
        AfterCreating?.Invoke(result);
        return Task.FromResult((result, inserted));
    }

    public Task<bool> TryMarkCreatedAsync(
        string pool, string tenantId, string runId, string instanceId, string? firstBookmarkId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        StartLedgerRecord? updated = null;
        lock (_sync)
        {
            var key = (pool, tenantId, runId);
            if (!_records.TryGetValue(key, out var existing) || existing.State != StartLedgerState.Creating)
                return Task.FromResult(false);
            updated = existing with
            {
                InstanceId = instanceId,
                FirstBookmarkId = firstBookmarkId,
                State = StartLedgerState.Created,
            };
            _records[key] = updated;
        }
        AfterCreated?.Invoke(updated);
        return Task.FromResult(true);
    }

    public Task MarkEndedByInstanceIdAsync(string instanceId, CancellationToken ct)
        => MarkEndedByInstanceIdsAsync(new[] { instanceId }, ct);

    public Task MarkEndedByInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (instanceIds.Count == 0) return Task.CompletedTask;
        foreach (var id in instanceIds) BeforeMarkEnded?.Invoke(id);
        var set = instanceIds.ToHashSet(StringComparer.Ordinal);
        lock (_sync)
        {
            foreach (var (key, rec) in _records.ToArray())
            {
                if (set.Contains(rec.InstanceId) && rec.State != StartLedgerState.Ended)
                    _records[key] = rec with { State = StartLedgerState.Ended };
            }
        }
        return Task.CompletedTask;
    }

    public Task MarkEndedAsync(string pool, string tenantId, string runId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        BeforeMarkEnded?.Invoke($"{pool}:{tenantId}:{runId}");
        lock (_sync)
        {
            var key = (pool, tenantId, runId);
            if (_records.TryGetValue(key, out var rec) && rec.State != StartLedgerState.Ended)
                _records[key] = rec with { State = StartLedgerState.Ended };
        }
        return Task.CompletedTask;
    }

    public Task EraseSeatRecordsByInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (instanceIds.Count == 0) return Task.CompletedTask;
        var set = instanceIds.ToHashSet(StringComparer.Ordinal);
        lock (_sync)
        {
            foreach (var (key, rec) in _records.ToArray())
            {
                if (set.Contains(rec.InstanceId))
                    _records[key] = rec with { SeatId = string.Empty, StartDevice = null, State = StartLedgerState.Ended };
            }
        }
        return Task.CompletedTask;
    }

    public Task EraseSeatRecordsAsync(string pool, string tenantId, string seatId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_sync)
        {
            foreach (var (key, rec) in _records.ToArray())
            {
                if (string.Equals(rec.Pool, pool, StringComparison.Ordinal)
                    && string.Equals(rec.TenantId, tenantId, StringComparison.Ordinal)
                    && string.Equals(rec.SeatId, seatId, StringComparison.Ordinal))
                {
                    _records[key] = rec with { SeatId = string.Empty, StartDevice = null, State = StartLedgerState.Ended };
                }
            }
        }
        return Task.CompletedTask;
    }
}

/// <summary>
/// PostgreSQL-backed permanent start ledger (<c>"Elsa"."tamma_brain_start_ledger"</c>).
/// Created once at startup under a cross-cell PostgreSQL advisory lock (no Elsa EF migration),
/// without affecting older cells sharing the same database.
/// </summary>
public sealed class PostgresWorkflowStartLedger : IWorkflowStartLedger
{
    public const string DefaultSchema = PostgresRunClaimFence.DefaultSchema;
    public const string TableName = "tamma_brain_start_ledger";
    private const string SchemaLockName = "tamma:brain-cell:start-ledger-schema";

    private readonly string _connectionString;
    private readonly string _schema;
    private readonly string _qualifiedTable;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private volatile bool _initialized;
    private volatile string? _failureReason;

    private readonly string _findSql;
    private readonly string _tryCreateSql;
    private readonly string _tryMarkCreatedSql;
    private readonly string _markEndedByIdsSql;
    private readonly string _markEndedKeySql;
    private readonly string _eraseByIdsSql;
    private readonly string _eraseBySeatSql;

    public PostgresWorkflowStartLedger(string connectionString, string schema = DefaultSchema)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("Connection string is required.", nameof(connectionString));
        if (string.IsNullOrWhiteSpace(schema))
            throw new ArgumentException("Schema name is required.", nameof(schema));

        _connectionString = connectionString;
        _schema = schema;
        _qualifiedTable = $"\"{schema}\".\"{TableName}\"";

        _findSql = $"""
            SELECT pool, tenant_id, run_id, seat_id, start_hash, start_device, instance_id,
                   first_bookmark_id, state, created_at, definition_version_id
            FROM {_qualifiedTable}
            WHERE pool = @pool AND tenant_id = @tenant AND run_id = @run;
            """;

        _tryCreateSql = $"""
            INSERT INTO {_qualifiedTable}
                (pool, tenant_id, run_id, seat_id, start_hash, start_device, instance_id,
                 first_bookmark_id, state, created_at, updated_at, definition_version_id)
            VALUES
                (@pool, @tenant, @run, @seat, @hash, @device, @inst,
                 NULL, '{StartLedgerState.Creating}', NOW(), NOW(), @defVer)
            ON CONFLICT (pool, tenant_id, run_id) DO NOTHING
            RETURNING pool, tenant_id, run_id, seat_id, start_hash, start_device, instance_id,
                      first_bookmark_id, state, created_at, definition_version_id;
            """;

        _tryMarkCreatedSql = $"""
            UPDATE {_qualifiedTable}
            SET instance_id = @inst,
                first_bookmark_id = @bm,
                state = '{StartLedgerState.Created}',
                updated_at = NOW()
            WHERE pool = @pool AND tenant_id = @tenant AND run_id = @run
              AND state = '{StartLedgerState.Creating}';
            """;

        _markEndedByIdsSql = $"""
            UPDATE {_qualifiedTable}
            SET state = '{StartLedgerState.Ended}',
                updated_at = NOW()
            WHERE instance_id = ANY(@ids)
              AND state <> '{StartLedgerState.Ended}';
            """;

        _markEndedKeySql = $"""
            UPDATE {_qualifiedTable}
            SET state = '{StartLedgerState.Ended}',
                updated_at = NOW()
            WHERE pool = @pool AND tenant_id = @tenant AND run_id = @run
              AND state <> '{StartLedgerState.Ended}';
            """;

        _eraseByIdsSql = $"""
            UPDATE {_qualifiedTable}
            SET seat_id = '',
                start_device = NULL,
                state = '{StartLedgerState.Ended}',
                updated_at = NOW()
            WHERE instance_id = ANY(@ids);
            """;

        _eraseBySeatSql = $"""
            UPDATE {_qualifiedTable}
            SET seat_id = '',
                start_device = NULL,
                state = '{StartLedgerState.Ended}',
                updated_at = NOW()
            WHERE pool = @pool AND tenant_id = @tenant AND seat_id = @seat;
            """;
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

            if (await TableReadyAsync(conn, ct).ConfigureAwait(false))
            {
                await VerifyWriteAccessAsync(conn, ct).ConfigureAwait(false);
                _failureReason = null;
                _initialized = true;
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
                    return;
                }

                if (!await SchemaExistsAsync(conn, ct).ConfigureAwait(false))
                {
                    await using var createSchema = new NpgsqlCommand($"CREATE SCHEMA \"{_schema}\";", conn);
                    await createSchema.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await using (var createTable = new NpgsqlCommand($"""
                    CREATE TABLE IF NOT EXISTS {_qualifiedTable} (
                        pool                  TEXT NOT NULL,
                        tenant_id             TEXT NOT NULL,
                        run_id                TEXT NOT NULL,
                        seat_id               TEXT NOT NULL,
                        start_hash            TEXT NULL,
                        start_device          TEXT NULL,
                        instance_id           TEXT NOT NULL,
                        first_bookmark_id     TEXT NULL,
                        state                 TEXT NOT NULL,
                        created_at            TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                        updated_at            TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                        definition_version_id TEXT NULL,
                        PRIMARY KEY (pool, tenant_id, run_id)
                    );
                    CREATE INDEX IF NOT EXISTS ix_tamma_brain_start_ledger_instance_id
                        ON {_qualifiedTable} (instance_id);
                    CREATE INDEX IF NOT EXISTS ix_tamma_brain_start_ledger_seat
                        ON {_qualifiedTable} (pool, tenant_id, seat_id)
                        WHERE seat_id <> '';
                    """, conn))
                {
                    await createTable.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await VerifyWriteAccessAsync(conn, ct).ConfigureAwait(false);
                _failureReason = null;
                _initialized = true;
            }
            finally
            {
                await using var unlockCmd = new NpgsqlCommand("SELECT pg_advisory_unlock(@k)", conn);
                unlockCmd.Parameters.AddWithValue("k", lockKey);
                try { await unlockCmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _failureReason = $"Start ledger schema unavailable: {ex.GetType().Name}: {ex.Message}";
            throw;
        }
        finally
        {
            _initGate.Release();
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
            SELECT COUNT(*) = 12
            FROM information_schema.columns
            WHERE table_schema = @schema
              AND table_name = @table
              AND column_name IN (
                  'pool', 'tenant_id', 'run_id', 'seat_id', 'start_hash', 'start_device',
                  'instance_id', 'first_bookmark_id', 'state', 'created_at', 'updated_at',
                  'definition_version_id'
              );
            """, conn);
        cmd.Parameters.AddWithValue("schema", _schema);
        cmd.Parameters.AddWithValue("table", TableName);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }

    private async Task VerifyWriteAccessAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var cmd = new NpgsqlCommand($"""
                INSERT INTO {_qualifiedTable}
                    (pool, tenant_id, run_id, seat_id, instance_id, state)
                VALUES ('__probe__', '__probe__', '__probe__', '', '__probe__', '{StartLedgerState.Creating}')
                ON CONFLICT (pool, tenant_id, run_id) DO UPDATE SET updated_at = NOW();
                DELETE FROM {_qualifiedTable}
                WHERE pool = '__probe__' AND tenant_id = '__probe__' AND run_id = '__probe__';
                """, conn, tx);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
        }
    }

    public async Task<StartLedgerRecord?> FindAsync(string pool, string tenantId, string runId, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_findSql, conn);
        cmd.Parameters.AddWithValue("pool", pool);
        cmd.Parameters.AddWithValue("tenant", tenantId);
        cmd.Parameters.AddWithValue("run", runId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadRecord(reader) : null;
    }

    public async Task<(StartLedgerRecord Record, bool Inserted)> TryCreateAsync(
        string pool, string tenantId, string runId, string seatId,
        string? startHash, string? startDevice, string instanceId, string? definitionVersionId, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using (var cmd = new NpgsqlCommand(_tryCreateSql, conn))
        {
            cmd.Parameters.AddWithValue("pool", pool);
            cmd.Parameters.AddWithValue("tenant", tenantId);
            cmd.Parameters.AddWithValue("run", runId);
            cmd.Parameters.AddWithValue("seat", seatId);
            cmd.Parameters.AddWithValue("hash", (object?)startHash ?? DBNull.Value);
            cmd.Parameters.AddWithValue("device", (object?)startDevice ?? DBNull.Value);
            cmd.Parameters.AddWithValue("inst", instanceId);
            cmd.Parameters.AddWithValue("defVer", (object?)definitionVersionId ?? DBNull.Value);
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
                return (ReadRecord(reader), true);
        }

        // Separate statement under READ COMMITTED takes a fresh MVCC snapshot guaranteed to see
        // the row just committed by the winning concurrent inserter.
        await using (var findCmd = new NpgsqlCommand(_findSql, conn))
        {
            findCmd.Parameters.AddWithValue("pool", pool);
            findCmd.Parameters.AddWithValue("tenant", tenantId);
            findCmd.Parameters.AddWithValue("run", runId);
            await using var reader = await findCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
                return (ReadRecord(reader), false);
        }

        throw new InvalidOperationException("Start ledger insert conflicted without a visible existing row.");
    }

    public async Task<bool> TryMarkCreatedAsync(
        string pool, string tenantId, string runId, string instanceId, string? firstBookmarkId, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_tryMarkCreatedSql, conn);
        cmd.Parameters.AddWithValue("pool", pool);
        cmd.Parameters.AddWithValue("tenant", tenantId);
        cmd.Parameters.AddWithValue("run", runId);
        cmd.Parameters.AddWithValue("inst", instanceId);
        cmd.Parameters.AddWithValue("bm", (object?)firstBookmarkId ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    public Task MarkEndedByInstanceIdAsync(string instanceId, CancellationToken ct)
        => MarkEndedByInstanceIdsAsync(new[] { instanceId }, ct);

    public async Task MarkEndedByInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
    {
        if (instanceIds.Count == 0) return;
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_markEndedByIdsSql, conn);
        cmd.Parameters.AddWithValue("ids", instanceIds.ToArray());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task MarkEndedAsync(string pool, string tenantId, string runId, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_markEndedKeySql, conn);
        cmd.Parameters.AddWithValue("pool", pool);
        cmd.Parameters.AddWithValue("tenant", tenantId);
        cmd.Parameters.AddWithValue("run", runId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task EraseSeatRecordsByInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
    {
        if (instanceIds.Count == 0) return;
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_eraseByIdsSql, conn);
        cmd.Parameters.AddWithValue("ids", instanceIds.ToArray());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task EraseSeatRecordsAsync(string pool, string tenantId, string seatId, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_eraseBySeatSql, conn);
        cmd.Parameters.AddWithValue("pool", pool);
        cmd.Parameters.AddWithValue("tenant", tenantId);
        cmd.Parameters.AddWithValue("seat", seatId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Marks start ledger rows as <see cref="StartLedgerState.Ended"/> inside an existing EF Core
    /// PostgreSQL transaction (last-line database guard when a created instance finishes or is deleted).
    /// Only transitions <c>created -> ended</c> so replacing an interrupted <c>creating</c> row is never
    /// prematurely marked ended. Wrapped in a savepoint so a transient ledger error can never abort a cancel or finish.
    /// </summary>
    internal async Task MarkEndedInTransactionAsync(
        DbConnection connection, DbTransaction transaction, IReadOnlyCollection<string> instanceIds, CancellationToken ct)
    {
        if (!_initialized || instanceIds.Count == 0
            || connection is not NpgsqlConnection npgsqlConn
            || transaction is not NpgsqlTransaction npgsqlTx)
            return;

        var sql = $"""
            UPDATE {_qualifiedTable}
            SET state = '{StartLedgerState.Ended}',
                updated_at = NOW()
            WHERE instance_id = ANY(@ids)
              AND state = '{StartLedgerState.Created}';
            """;
        await using (var sp = new NpgsqlCommand("SAVEPOINT tamma_start_ledger_end", npgsqlConn, npgsqlTx))
            await sp.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        try
        {
            await using var cmd = new NpgsqlCommand(sql, npgsqlConn, npgsqlTx);
            cmd.Parameters.AddWithValue("ids", instanceIds.ToArray());
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await using var rel = new NpgsqlCommand("RELEASE SAVEPOINT tamma_start_ledger_end", npgsqlConn, npgsqlTx);
            await rel.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try
            {
                await using var rb = new NpgsqlCommand("ROLLBACK TO SAVEPOINT tamma_start_ledger_end", npgsqlConn, npgsqlTx);
                await rb.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
        }
    }

    /// <summary>
    /// Marks start ledger rows as <see cref="StartLedgerState.Ended"/> for any leased instance ids
    /// whose row no longer exists in <c>"Elsa"."WorkflowInstances"</c> inside the active transaction.
    /// Wrapped in a savepoint so a transient ledger error can never abort a deletion.
    /// </summary>
    internal async Task MarkDeletedInstancesEndedInTransactionAsync(
        DbConnection connection, DbTransaction transaction, IReadOnlyList<RunClaimLease> leases, CancellationToken ct)
    {
        if (!_initialized || leases.Count == 0
            || connection is not NpgsqlConnection npgsqlConn
            || transaction is not NpgsqlTransaction npgsqlTx)
            return;

        var ids = leases.Select(l => l.InstanceId).Distinct(StringComparer.Ordinal).ToArray();
        var sql = $"""
            UPDATE {_qualifiedTable} s
            SET state = '{StartLedgerState.Ended}',
                updated_at = NOW()
            WHERE s.instance_id = ANY(@ids)
              AND s.state = '{StartLedgerState.Created}'
              AND NOT EXISTS (
                  SELECT 1 FROM "{_schema}"."WorkflowInstances" w WHERE w."Id" = s.instance_id
              );
            """;
        await using (var sp = new NpgsqlCommand("SAVEPOINT tamma_start_ledger_del", npgsqlConn, npgsqlTx))
            await sp.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        try
        {
            await using var cmd = new NpgsqlCommand(sql, npgsqlConn, npgsqlTx);
            cmd.Parameters.AddWithValue("ids", ids);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await using var rel = new NpgsqlCommand("RELEASE SAVEPOINT tamma_start_ledger_del", npgsqlConn, npgsqlTx);
            await rel.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try
            {
                await using var rb = new NpgsqlCommand("ROLLBACK TO SAVEPOINT tamma_start_ledger_del", npgsqlConn, npgsqlTx);
                await rb.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private static StartLedgerRecord ReadRecord(NpgsqlDataReader reader) => new(
        Pool: reader.GetString(0),
        TenantId: reader.GetString(1),
        RunId: reader.GetString(2),
        SeatId: reader.GetString(3),
        StartHash: reader.IsDBNull(4) ? null : reader.GetString(4),
        StartDevice: reader.IsDBNull(5) ? null : reader.GetString(5),
        InstanceId: reader.GetString(6),
        FirstBookmarkId: reader.IsDBNull(7) ? null : reader.GetString(7),
        State: reader.GetString(8),
        CreatedAt: reader.GetFieldValue<DateTimeOffset>(9),
        DefinitionVersionId: reader.IsDBNull(10) ? null : reader.GetString(10));
}
