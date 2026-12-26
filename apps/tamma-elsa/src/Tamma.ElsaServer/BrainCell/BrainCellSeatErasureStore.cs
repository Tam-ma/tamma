using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Data;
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

/// <summary>Thrown when a write or reservation is refused because the seat or instance is erased.</summary>
public sealed class SeatErasedException(string message) : InvalidOperationException(message);

/// <summary>Thrown when an existing owner row conflicts with the caller's pool, tenant, seat, parent, or definition.</summary>
public sealed class SeatOwnerConflictException(string message) : InvalidOperationException(message);

/// <summary>Thrown when a seat lock or database operation exceeds the request deadline.</summary>
public sealed class SeatBusyException(string message, Exception? inner = null) : TimeoutException(message, inner);

/// <summary>SQLSTATE and exception helpers for database-enforced erased-instance refusals.</summary>
public static class SeatErasureErrors
{
    /// <summary>Custom PostgreSQL SQLSTATE raised by <c>tamma_guard_erased_instance()</c>.</summary>
    public const string ErasedSqlState = "P0410";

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
}

/// <summary>
/// Backing store for per-run ownership (<c>tamma_brain_run_owners</c>), short-lived hashed seat
/// erasure marks (<c>tamma_brain_seat_erasures</c>), database write-guard triggers, and the single
/// shared delete path across all per-instance tables.
/// </summary>
public interface ISeatErasureStore
{
    bool IsReady { get; }
    bool TriggersHealthy { get; }
    string? FailureReason { get; }

    Task EnsureSchemaAsync(CancellationToken ct = default);
    Task<bool> VerifyTriggersEnabledAsync(CancellationToken ct = default);

    Task ReserveOwnerAsync(
        string instanceId, string rootId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct);
    Task<string?> TryGetRootIdAsync(string instanceId, CancellationToken ct);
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
        bool deleteClaimRows,
        bool deleteOwnerRows,
        CancellationToken ct,
        IServiceProvider? services = null);
    Task<bool> AnyInstanceRowsExistAsync(
        IReadOnlyCollection<string> instanceIds, CancellationToken ct, IServiceProvider? services = null);
    Task ClearErasedOwnerIdentifiersAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct);

    Task<int> RunSecondPassBatchAsync(
        string pool, DateTimeOffset erasedBefore, int limit, CancellationToken ct, IServiceProvider? services = null);
    Task<int> PruneExpiredMarksAsync(CancellationToken ct);
    Task<long> CountUnownedBrainInstancesAsync(
        IReadOnlyCollection<string> brainDefinitionIds, CancellationToken ct, IServiceProvider? services = null);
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

    public bool IsReady => true;
    public bool TriggersHealthy { get; set; } = true;
    public string? FailureReason => TriggersHealthy ? null : "seat_erasure_triggers_missing";
    public IReadOnlyDictionary<string, OwnerRow> OwnersForTesting => _owners;

    public Task EnsureSchemaAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task<bool> VerifyTriggersEnabledAsync(CancellationToken ct = default) => Task.FromResult(TriggersHealthy);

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
        if (string.IsNullOrWhiteSpace(instanceId) || string.IsNullOrWhiteSpace(rootId)
            || string.IsNullOrWhiteSpace(pool) || string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(seatId))
            throw new SeatOwnerConflictException("Ownership identifiers must be non-empty.");

        var hash = SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId);
        var gate = GateFor(hash);
        if (!await gate.WaitAsync(timeout, ct).ConfigureAwait(false))
            throw new SeatBusyException("Timed out waiting for seat lock.");
        try
        {
            if (IsMarkActive(hash))
                throw new SeatErasedException("Seat erasure mark is active.");

            lock (_ownerLock)
            {
                if (_owners.TryGetValue(instanceId, out var existing))
                {
                    if (existing.ErasedAt is not null)
                        throw new SeatErasedException("Instance owner row is erased.");
                    if (!string.Equals(existing.Pool, pool, StringComparison.Ordinal)
                        || !string.Equals(existing.TenantId, tenantId, StringComparison.Ordinal)
                        || !string.Equals(existing.SeatId, seatId, StringComparison.Ordinal)
                        || !string.Equals(existing.RootId, rootId, StringComparison.Ordinal))
                        throw new SeatOwnerConflictException("Existing owner row does not match caller.");
                    return;
                }
                _owners[instanceId] = new OwnerRow(instanceId, rootId, pool, tenantId, seatId, hash, _time.GetUtcNow(), null);
            }
        }
        finally { gate.Release(); }
    }

    public Task<string?> TryGetRootIdAsync(string instanceId, CancellationToken ct)
        => Task.FromResult(_owners.TryGetValue(instanceId, out var row) ? row.RootId : null);

    public async Task CleanupHalfStartedChildAsync(
        string childId, string parentId, string rootId, string expectedDefinitionId,
        string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct, IServiceProvider? services = null)
    {
        lock (_ownerLock)
        {
            if (!_owners.TryGetValue(childId, out var existing))
                throw new SeatOwnerConflictException("Child instance has no active owner row.");
            if (existing.ErasedAt is not null)
                throw new SeatErasedException("Child instance owner is erased.");
            if (!string.Equals(existing.Pool, pool, StringComparison.Ordinal)
                || !string.Equals(existing.TenantId, tenantId, StringComparison.Ordinal)
                || !string.Equals(existing.SeatId, seatId, StringComparison.Ordinal)
                || !string.Equals(existing.RootId, rootId, StringComparison.Ordinal))
                throw new SeatOwnerConflictException("Child instance owner does not match.");
        }

        if (services?.GetService<IWorkflowInstanceStore>() is { } instStore)
        {
            var inst = await instStore.FindAsync(new WorkflowInstanceFilter { Id = childId }, ct).ConfigureAwait(false);
            if (inst is not null
                && (!string.Equals(inst.ParentWorkflowInstanceId, parentId, StringComparison.Ordinal)
                    || !string.Equals(inst.DefinitionId, expectedDefinitionId, StringComparison.Ordinal)))
                throw new SeatOwnerConflictException("Child instance parent or definition does not match.");
        }

        await DeleteInstancesByIdsAsync(new[] { childId }, deleteClaimRows: true, deleteOwnerRows: false, ct, services).ConfigureAwait(false);
    }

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

    public Task<IReadOnlyList<string>> MarkSeatOwnersErasedAndListIdsAsync(
        string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct)
    {
        var hash = SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId);
        var now = _time.GetUtcNow();
        var ids = new List<string>();
        lock (_ownerLock)
        {
            foreach (var row in _owners.Values.Where(o => string.Equals(o.SeatHash, hash, StringComparison.Ordinal))
                         .OrderBy(o => o.InstanceId, StringComparer.Ordinal).ToList())
            {
                _owners[row.InstanceId] = row with { ErasedAt = now };
                ids.Add(row.InstanceId);
            }
        }
        return Task.FromResult<IReadOnlyList<string>>(ids);
    }

    public async Task<long> DeleteInstancesByIdsAsync(
        IReadOnlyCollection<string> instanceIds, bool deleteClaimRows, bool deleteOwnerRows,
        CancellationToken ct, IServiceProvider? services = null)
    {
        if (instanceIds.Count == 0) return 0;
        var ids = instanceIds.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();

        if (!deleteClaimRows && services?.GetService<IRunClaimFence>() is InMemoryRunClaimFence memFence)
        {
            foreach (var lease in WorkflowRunClaimContext.CurrentLeases)
                if (!await memFence.IsCurrentAsync(lease.InstanceId, lease.Generation, ct).ConfigureAwait(false))
                    throw new RunClaimLostException(lease.InstanceId, lease.Generation, -1);
        }

        long deleted = 0;
        if (services is not null)
        {
            if (services.GetService<IBookmarkQueueStore>() is { } q)
                foreach (var id in ids)
                    await q.DeleteAsync(new BookmarkQueueFilter { WorkflowInstanceId = id }, ct).ConfigureAwait(false);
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
            {
                if (deleteClaimRows)
                    fence.RemoveClaimsForTesting(ids);
                else
                {
                    foreach (var lease in WorkflowRunClaimContext.CurrentLeases)
                        if (ids.Contains(lease.InstanceId, StringComparer.Ordinal))
                            await fence.ClearBookmarkClaimAsync(lease.InstanceId, lease.Generation, CancellationToken.None).ConfigureAwait(false);
                }
            }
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

    public Task ClearErasedOwnerIdentifiersAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
    {
        lock (_ownerLock)
        {
            foreach (var id in instanceIds)
                if (_owners.TryGetValue(id, out var cur))
                    _owners[id] = cur with { TenantId = null, SeatId = null };
        }
        return Task.CompletedTask;
    }

    public async Task<int> RunSecondPassBatchAsync(
        string pool, DateTimeOffset erasedBefore, int limit, CancellationToken ct, IServiceProvider? services = null)
    {
        List<string> ids;
        lock (_ownerLock)
        {
            ids = _owners.Values
                .Where(o => string.Equals(o.Pool, pool, StringComparison.Ordinal)
                            && o.ErasedAt is { } at && at <= erasedBefore)
                .OrderBy(o => o.InstanceId, StringComparer.Ordinal)
                .Take(limit)
                .Select(o => o.InstanceId)
                .ToList();
        }
        if (ids.Count == 0) return 0;
        await DeleteInstancesByIdsAsync(ids, deleteClaimRows: true, deleteOwnerRows: true, ct, services).ConfigureAwait(false);
        return ids.Count;
    }

    public Task<int> PruneExpiredMarksAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var pruned = 0;
        foreach (var kv in _marks)
            if (kv.Value <= now && _marks.TryRemove(kv.Key, out _)) pruned++;
        return Task.FromResult(pruned);
    }

    public async Task<long> CountUnownedBrainInstancesAsync(
        IReadOnlyCollection<string> brainDefinitionIds, CancellationToken ct, IServiceProvider? services = null)
    {
        if (brainDefinitionIds.Count == 0 || services?.GetService<IWorkflowInstanceStore>() is not { } store)
            return 0;
        var defSet = brainDefinitionIds.ToHashSet(StringComparer.Ordinal);
        var summaries = await store.SummarizeManyAsync(new WorkflowInstanceFilter(), ct).ConfigureAwait(false);
        return summaries.LongCount(s => defSet.Contains(s.DefinitionId) && !_owners.ContainsKey(s.Id));
    }
}

/// <summary>
/// PostgreSQL store for <c>"Elsa"."tamma_brain_run_owners"</c>,
/// <c>"Elsa"."tamma_brain_seat_erasures"</c>, and the database-level
/// <c>BEFORE INSERT OR UPDATE</c> write-guard triggers on all per-instance Elsa tables and
/// <c>tamma_brain_run_claims</c>.
/// </summary>
public sealed class PostgresSeatErasureStore : ISeatErasureStore
{
    public const string DefaultSchema = "Elsa";
    public const string ErasuresTableName = "tamma_brain_seat_erasures";
    public const string OwnersTableName = "tamma_brain_run_owners";
    public const string GuardFunctionName = "tamma_guard_erased_instance";
    public const string GuardTriggerName = "trg_tamma_guard_erased_instance";
    public const string SchemaLockName = "tamma:seat-erasure:schema";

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
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private volatile bool _initialized;
    private volatile bool _triggersHealthy;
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
    public bool TriggersHealthy => _triggersHealthy;
    public string? FailureReason => _failureReason;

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
                && await CheckTriggersOnConnAsync(conn, ct).ConfigureAwait(false))
            {
                await VerifyWriteAccessAsync(conn, ct).ConfigureAwait(false);
                _triggersHealthy = true;
                _failureReason = null;
                _initialized = true;
                return;
            }

            var lockKey = PostgresAdvisoryDistributedLockProvider.ComputeAdvisoryKey($"{SchemaLockName}:{_schema}");
            await ExecAsync(conn, null, "SELECT pg_advisory_lock(@k)", ct, ("k", lockKey)).ConfigureAwait(false);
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

                if (!await CheckTriggersOnConnAsync(conn, ct).ConfigureAwait(false))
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
            }
            finally
            {
                try { if (conn.State == ConnectionState.Open) await ExecAsync(conn, null, "SELECT pg_advisory_unlock(@k)", CancellationToken.None, ("k", lockKey)).ConfigureAwait(false); }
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
                        WHERE b."Id" = NEW."BookmarkId";
                    END IF;
                ELSE
                    v_id := NEW."WorkflowInstanceId";
                END IF;

                IF v_id IS NULL OR v_id = '' THEN
                    RETURN NEW;
                END IF;

                SELECT o.erased_at INTO v_erased_at
                FROM "{_schema}"."{OwnersTableName}" o
                WHERE o.instance_id = v_id
                FOR SHARE;

                IF FOUND AND v_erased_at IS NOT NULL THEN
                    RAISE EXCEPTION 'tamma_instance_erased' USING ERRCODE = '{SeatErasureErrors.ErasedSqlState}';
                END IF;

                RETURN NEW;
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

            var triggerExists = await ScalarAsync(conn, null, """
                SELECT EXISTS (
                    SELECT 1 FROM pg_trigger t
                    INNER JOIN pg_class c ON c.oid = t.tgrelid
                    INNER JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname = @s AND c.relname = @t AND t.tgname = @trg AND NOT t.tgisinternal
                );
                """, ct, ("s", _schema), ("t", table), ("trg", GuardTriggerName)).ConfigureAwait(false) is true;
            if (!triggerExists)
            {
                await ExecAsync(conn, null, $"""
                    CREATE TRIGGER {GuardTriggerName}
                    BEFORE INSERT OR UPDATE ON "{_schema}"."{table}"
                    FOR EACH ROW EXECUTE FUNCTION "{_schema}".{GuardFunctionName}();
                    """, ct).ConfigureAwait(false);
            }
        }
    }

    public async Task<bool> VerifyTriggersEnabledAsync(CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        var ok = await CheckTriggersOnConnAsync(conn, ct).ConfigureAwait(false);
        _triggersHealthy = ok;
        _failureReason = ok ? null : "seat_erasure_triggers_missing";
        return ok;
    }

    private async Task<bool> CheckTriggersOnConnAsync(NpgsqlConnection conn, CancellationToken ct)
        => await ScalarAsync(conn, null, """
            SELECT COUNT(*) = @expected
            FROM pg_trigger t
            INNER JOIN pg_class c ON c.oid = t.tgrelid
            INNER JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @s
              AND c.relname = ANY(@tables)
              AND t.tgname = @trg
              AND NOT t.tgisinternal
              AND t.tgenabled IN ('O', 'A');
            """, ct,
            ("expected", GuardedTables.Count),
            ("s", _schema),
            ("tables", GuardedTables.ToArray()),
            ("trg", GuardTriggerName)).ConfigureAwait(false) is true;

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

    public async Task ReserveOwnerAsync(
        string instanceId, string rootId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(instanceId) || string.IsNullOrWhiteSpace(rootId)
            || string.IsNullOrWhiteSpace(pool) || string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(seatId))
            throw new SeatOwnerConflictException("Ownership identifiers must be non-empty.");

        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        var seatHash = SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId);
        var lockKey = SeatErasureKeys.ComputeAdvisoryLockKey(pool, tenantId, seatId);
        var now = _time.GetUtcNow().UtcDateTime;

        await RunTimedTxAsync(timeout, ct, async (conn, tx, opCt) =>
        {
            await ExecAsync(conn, tx, $"SET LOCAL lock_timeout = '{ClampMs(timeout)}ms'; SELECT pg_advisory_xact_lock_shared(@k);", opCt, ("k", lockKey))
                .ConfigureAwait(false);

            if (await ScalarAsync(conn, tx, $"SELECT EXISTS (SELECT 1 FROM {_erasuresTable} WHERE entry_key = @k AND expires_at > @now);", opCt,
                    ("k", SeatErasureKeys.SeatMarkKey(seatHash)), ("now", now)).ConfigureAwait(false) is true)
                throw new SeatErasedException("Seat erasure mark is active.");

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
                    return;
                }
            }

            await ExecAsync(conn, tx, $"""
                INSERT INTO {_ownersTable} (instance_id, root_id, pool, tenant_id, seat_id, seat_hash, created_at)
                VALUES (@id, @rootId, @pool, @tenant, @seat, @hash, @now);
                """, opCt,
                ("id", instanceId), ("rootId", rootId), ("pool", pool), ("tenant", tenantId), ("seat", seatId), ("hash", seatHash), ("now", now))
                .ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    public Task<string?> TryGetRootIdAsync(string instanceId, CancellationToken ct)
        => WithConnAsync(async conn =>
            await ScalarAsync(conn, null, $"SELECT root_id FROM {_ownersTable} WHERE instance_id = @id;", ct, ("id", instanceId)).ConfigureAwait(false)
                is string s && s.Length > 0 ? s : null, ct);

    public async Task CleanupHalfStartedChildAsync(
        string childId, string parentId, string rootId, string expectedDefinitionId,
        string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct, IServiceProvider? services = null)
    {
        if (string.IsNullOrWhiteSpace(childId) || string.IsNullOrWhiteSpace(parentId) || string.IsNullOrWhiteSpace(rootId)
            || string.IsNullOrWhiteSpace(expectedDefinitionId) || string.IsNullOrWhiteSpace(pool)
            || string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(seatId))
            throw new SeatOwnerConflictException("Child cleanup identifiers must be non-empty.");

        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await RunTimedTxAsync(timeout, ct, async (conn, tx, opCt) =>
        {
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

            await using (var instCmd = BuildCmd(conn, tx, $"""
                SELECT "ParentWorkflowInstanceId", "DefinitionId"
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
                    if (!string.Equals(curParent, parentId, StringComparison.Ordinal)
                        || !string.Equals(curDef, expectedDefinitionId, StringComparison.Ordinal))
                        throw new SeatOwnerConflictException("Child instance parent or definition does not match.");
                }
            }

            await DeleteTablesInTxAsync(conn, tx, new[] { childId }, deleteClaimRows: true, deleteOwnerRows: false, opCt).ConfigureAwait(false);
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
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        var lockKey = SeatErasureKeys.ComputeAdvisoryLockKey(pool, tenantId, seatId);
        await RunTimedTxAsync(timeout, ct, (conn, tx, opCt) =>
            ExecAsync(conn, tx, $"SET LOCAL lock_timeout = '{ClampMs(timeout)}ms'; SELECT pg_advisory_xact_lock(@k);", opCt, ("k", lockKey)))
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> MarkSeatOwnersErasedAndListIdsAsync(
        string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        var hash = SeatErasureKeys.ComputeSeatHash(pool, tenantId, seatId);
        var now = _time.GetUtcNow().UtcDateTime;
        var ids = new List<string>();

        await RunTimedTxAsync(timeout, ct, async (conn, tx, opCt) =>
        {
            await ExecAsync(conn, tx, $"SET LOCAL lock_timeout = '{ClampMs(timeout)}ms';", opCt).ConfigureAwait(false);
            // Lock all owner rows for this seat in ascending id order (waiting for any in-flight
            // trigger FOR SHARE holders to commit) and set erased_at to now (moving the 24h window).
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
        IReadOnlyCollection<string> instanceIds, bool deleteClaimRows, bool deleteOwnerRows,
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
            if (!deleteClaimRows && leases.Count > 0)
                await PostgresRunClaimFence.VerifyInTransactionAsync(conn, tx, leases, ct).ConfigureAwait(false);

            var deleted = await DeleteTablesInTxAsync(conn, tx, ids, deleteClaimRows, deleteOwnerRows, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return deleted;
        }
        catch { try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { } throw; }
    }

    private async Task<long> DeleteTablesInTxAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string[] ids, bool deleteClaimRows, bool deleteOwnerRows, CancellationToken ct)
    {
        // Delete queue items attached directly or via one of the run's bookmarks BEFORE deleting bookmarks.
        await ExecAsync(conn, tx, $"""
            DELETE FROM {_bookmarkQueueItemsTable}
            WHERE "WorkflowInstanceId" = ANY(@ids)
               OR "BookmarkId" IN (SELECT "Id" FROM {_bookmarksTable} WHERE "WorkflowInstanceId" = ANY(@ids));
            """, ct, ("ids", ids)).ConfigureAwait(false);
        await ExecAsync(conn, tx, $"""DELETE FROM {_bookmarksTable} WHERE "WorkflowInstanceId" = ANY(@ids);""", ct, ("ids", ids)).ConfigureAwait(false);
        await ExecAsync(conn, tx, $"""DELETE FROM {_inboxMessagesTable} WHERE "WorkflowInstanceId" = ANY(@ids);""", ct, ("ids", ids)).ConfigureAwait(false);
        await ExecAsync(conn, tx, $"""DELETE FROM {_activityRecordsTable} WHERE "WorkflowInstanceId" = ANY(@ids);""", ct, ("ids", ids)).ConfigureAwait(false);
        await ExecAsync(conn, tx, $"""DELETE FROM {_executionLogsTable} WHERE "WorkflowInstanceId" = ANY(@ids);""", ct, ("ids", ids)).ConfigureAwait(false);
        var deleted = await ExecAsync(conn, tx, $"""DELETE FROM {_instancesTable} WHERE "Id" = ANY(@ids);""", ct, ("ids", ids)).ConfigureAwait(false);

        if (deleteClaimRows)
        {
            await ExecAsync(conn, tx, $"DELETE FROM {_claimsTable} WHERE instance_id = ANY(@ids);", ct, ("ids", ids)).ConfigureAwait(false);
        }
        else
        {
            await ExecAsync(conn, tx, $"""
                UPDATE {_claimsTable} SET claimed_bookmark_id = NULL, claimed_input_json = NULL, updated_at = NOW()
                WHERE instance_id = ANY(@ids) AND (claimed_bookmark_id IS NOT NULL OR claimed_input_json IS NOT NULL);
                """, ct, ("ids", ids)).ConfigureAwait(false);
        }

        if (deleteOwnerRows)
            await ExecAsync(conn, tx, $"DELETE FROM {_ownersTable} WHERE instance_id = ANY(@ids);", ct, ("ids", ids)).ConfigureAwait(false);

        return deleted;
    }

    public Task<bool> AnyInstanceRowsExistAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct, IServiceProvider? services = null)
        => instanceIds.Count == 0 ? Task.FromResult(false) : WithConnAsync(async conn => await ScalarAsync(conn, null, $"""
            SELECT EXISTS (SELECT 1 FROM {_instancesTable} WHERE "Id" = ANY(@ids))
                OR EXISTS (SELECT 1 FROM {_bookmarksTable} WHERE "WorkflowInstanceId" = ANY(@ids))
                OR EXISTS (SELECT 1 FROM {_bookmarkQueueItemsTable} WHERE "WorkflowInstanceId" = ANY(@ids))
                OR EXISTS (SELECT 1 FROM {_inboxMessagesTable} WHERE "WorkflowInstanceId" = ANY(@ids))
                OR EXISTS (SELECT 1 FROM {_activityRecordsTable} WHERE "WorkflowInstanceId" = ANY(@ids))
                OR EXISTS (SELECT 1 FROM {_executionLogsTable} WHERE "WorkflowInstanceId" = ANY(@ids))
                OR EXISTS (SELECT 1 FROM {_claimsTable} WHERE instance_id = ANY(@ids));
            """, ct, ("ids", instanceIds.ToArray())).ConfigureAwait(false) is true, ct);

    public Task ClearErasedOwnerIdentifiersAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
        => instanceIds.Count == 0 ? Task.CompletedTask : WithConnAsync(conn => ExecAsync(conn, null,
            $"UPDATE {_ownersTable} SET tenant_id = NULL, seat_id = NULL WHERE instance_id = ANY(@ids);",
            ct, ("ids", instanceIds.ToArray())), ct);

    public async Task<int> RunSecondPassBatchAsync(
        string pool, DateTimeOffset erasedBefore, int limit, CancellationToken ct, IServiceProvider? services = null)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            var ids = new List<string>();
            await using (var sel = BuildCmd(conn, tx, $"""
                SELECT instance_id
                FROM {_ownersTable}
                WHERE pool = @p AND erased_at IS NOT NULL AND erased_at <= @c
                ORDER BY instance_id
                LIMIT @l
                FOR UPDATE SKIP LOCKED;
                """, ("p", pool), ("c", erasedBefore.UtcDateTime), ("l", limit)))
            await using (var r = await sel.ExecuteReaderAsync(ct).ConfigureAwait(false))
                while (await r.ReadAsync(ct).ConfigureAwait(false)) ids.Add(r.GetString(0));

            if (ids.Count == 0)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return 0;
            }

            await DeleteTablesInTxAsync(conn, tx, ids.ToArray(), deleteClaimRows: true, deleteOwnerRows: true, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return ids.Count;
        }
        catch { try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { } throw; }
    }

    public Task<int> PruneExpiredMarksAsync(CancellationToken ct)
        => WithConnAsync(async conn => (int)await ExecAsync(conn, null,
            $"DELETE FROM {_erasuresTable} WHERE expires_at <= @now;", ct, ("now", _time.GetUtcNow().UtcDateTime)).ConfigureAwait(false), ct);

    public Task<long> CountUnownedBrainInstancesAsync(
        IReadOnlyCollection<string> brainDefinitionIds, CancellationToken ct, IServiceProvider? services = null)
        => brainDefinitionIds.Count == 0
            ? Task.FromResult(0L)
            : WithConnAsync(async conn => Convert.ToInt64(await ScalarAsync(conn, null, $"""
                SELECT COUNT(*)
                FROM {_instancesTable} w
                WHERE w."DefinitionId" = ANY(@defs)
                  AND NOT EXISTS (SELECT 1 FROM {_ownersTable} o WHERE o.instance_id = w."Id");
                """, ct, ("defs", brainDefinitionIds.ToArray())).ConfigureAwait(false)), ct);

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
