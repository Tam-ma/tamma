using System.Collections.Concurrent;
using System.Data.Common;
using Elsa.Common.Entities;
using Elsa.Common.Models;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Models;
using Elsa.Workflows.State;
using Npgsql;
using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>Lifecycle states of a durable start record.</summary>
public static class StartLedgerState
{
    public const string Creating = "creating";
    public const string Created = "created";
    public const string Ended = "ended";
}

/// <summary>
/// Ambient guard used ONLY while replacing a replaceable <c>creating</c> half-made instance so
/// the delete interceptor does not transition its <c>creating</c> record to <c>ended</c>.
/// </summary>
internal static class WorkflowStartLedgerContext
{
    private static readonly AsyncLocal<int> SuppressDepth = new();

    public static bool IsSuppressingDeleteEndMark => SuppressDepth.Value > 0;

    public static IDisposable SuppressEndOnDelete()
    {
        SuppressDepth.Value++;
        return new Scope();
    }

    private sealed class Scope : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0 && SuppressDepth.Value > 0)
                SuppressDepth.Value--;
        }
    }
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
    /// with <c>Inserted: false</c> if one already exists. Never alters <c>created_at</c> of an existing row.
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
    /// Updates <paramref name="startDevice"/> and/or <paramref name="definitionVersionId"/> on a record
    /// that is still in state <see cref="StartLedgerState.Creating"/>. Returns <c>true</c> only if the
    /// record was still <c>creating</c>.
    /// </summary>
    Task<bool> TryUpdateCreatingAsync(
        string pool,
        string tenantId,
        string runId,
        string? startDevice,
        string? definitionVersionId,
        CancellationToken ct);

    /// <summary>
    /// Transitions a record from <see cref="StartLedgerState.Creating"/> to <see cref="StartLedgerState.Created"/>,
    /// storing <paramref name="instanceId"/>, <paramref name="firstBookmarkId"/>, and optionally updating
    /// <paramref name="startDevice"/> / <paramref name="definitionVersionId"/> in the same atomic write.
    /// Returns <c>true</c> only when this call performed the <c>creating -> created</c> transition.
    /// </summary>
    Task<bool> TryMarkCreatedAsync(
        string pool,
        string tenantId,
        string runId,
        string instanceId,
        string? firstBookmarkId,
        CancellationToken ct,
        string? startDevice = null,
        string? definitionVersionId = null);

    /// <summary>
    /// Adopts a pre-ledger root run into the ledger (with <c>start_hash = NULL</c> and <c>start_device = NULL</c>)
    /// when no record exists yet, preserving <paramref name="createdAt"/> and returning the current record.
    /// Never overwrites an already-committed record.
    /// </summary>
    Task<StartLedgerRecord> TryAdoptAsync(
        string pool,
        string tenantId,
        string runId,
        string seatId,
        string instanceId,
        string? firstBookmarkId,
        string state,
        DateTimeOffset createdAt,
        string? definitionVersionId,
        CancellationToken ct);

    /// <summary>
    /// Atomically adopts a pre-ledger root run directly as <see cref="StartLedgerState.Ended"/> or
    /// transitions an existing <c>creating</c>/<c>created</c> record to <c>ended</c>, preserving <c>created_at</c>.
    /// </summary>
    Task AdoptOrMarkEndedAsync(
        string pool,
        string tenantId,
        string runId,
        string seatId,
        string instanceId,
        DateTimeOffset createdAt,
        string? definitionVersionId,
        CancellationToken ct);

    /// <summary>
    /// Seat erasure: atomically adopts a pre-ledger root run or updates an existing record to
    /// <see cref="StartLedgerState.Ended"/> with <c>seat_id</c> and <c>start_device</c> emptied,
    /// preserving <c>created_at</c>.
    /// </summary>
    Task AdoptOrEraseSeatRecordAsync(
        string pool,
        string tenantId,
        string runId,
        string instanceId,
        DateTimeOffset createdAt,
        string? definitionVersionId,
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

/// <summary>
/// Bounded, repeatable startup adoption of pre-ledger Brain root workflow instances into
/// <see cref="IWorkflowStartLedger"/>. Runs not reached during startup are also adopted on every
/// touch (start, cancel, finish, retention, and seat erasure) before any deletion.
/// </summary>
internal static class WorkflowStartLedgerAdoption
{
    public const int PageSize = 200;
    public const int MaxPages = 10;

    public static async Task<int> AdoptExistingRootsAsync(
        IWorkflowInstanceStore store,
        IWorkflowStartLedger ledger,
        CellPool pool,
        ILogger? logger,
        CancellationToken ct)
    {
        var adopted = 0;
        var poolWire = pool.ToWire();
        for (var page = 0; page < MaxPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            var summaries = await store.SummarizeManyAsync(
                new WorkflowInstanceFilter(),
                PageArgs.FromRange(page * PageSize, PageSize),
                new WorkflowInstanceOrder<string>(x => x.Id, OrderDirection.Ascending),
                ct).ConfigureAwait(false);
            if (summaries.Items.Count == 0) break;

            var ids = summaries.Items.Select(s => s.Id).ToList();
            List<WorkflowInstance> loaded;
            try
            {
                loaded = (await store.FindManyAsync(new WorkflowInstanceFilter { Ids = ids }, ct).ConfigureAwait(false)).ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                loaded = new List<WorkflowInstance>(ids.Count);
                foreach (var id in ids)
                {
                    try
                    {
                        var one = await store.FindAsync(new WorkflowInstanceFilter { Id = id }, ct).ConfigureAwait(false);
                        if (one is not null) loaded.Add(one);
                    }
                    catch (Exception oneEx) when (oneEx is not OperationCanceledException)
                    {
                        logger?.LogWarning("Start ledger startup adoption skipped unreadable instance {InstanceId} ({Error})",
                            id, oneEx.GetType().Name);
                    }
                }
            }

            foreach (var inst in loaded)
            {
                ct.ThrowIfCancellationRequested();
                if (!string.IsNullOrEmpty(inst.ParentWorkflowInstanceId)) continue;
                var state = inst.WorkflowState;
                if (!ElsaBrainCellBridgeService.IsRunOf(state, pool)) continue;
                var tenantId = ElsaBrainCellBridgeService.PropString(state, ElsaBrainCellBridgeService.PropTenant);
                var runId = ElsaBrainCellBridgeService.PropString(state, ElsaBrainCellBridgeService.PropRunId) ?? inst.CorrelationId;
                if (string.IsNullOrEmpty(tenantId) || string.IsNullOrEmpty(runId)) continue;

                var seatId = ElsaBrainCellBridgeService.PropString(state, ElsaBrainCellBridgeService.PropSeat) ?? string.Empty;
                var (ledgerState, firstBm) = ClassifyForAdoption(state);
                try
                {
                    await ledger.TryAdoptAsync(
                        poolWire, tenantId, runId, seatId, inst.Id, firstBm, ledgerState,
                        inst.CreatedAt, inst.DefinitionVersionId, ct).ConfigureAwait(false);
                    adopted++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogWarning("Start ledger startup adoption skipped instance {InstanceId} ({Error})",
                        inst.Id, ex.GetType().Name);
                }
            }

            if (summaries.Items.Count < PageSize) break;
        }
        return adopted;
    }

    internal static (string State, string? FirstBookmarkId) ClassifyForAdoption(WorkflowState state)
    {
        if (state.Status == WorkflowStatus.Finished)
            return (StartLedgerState.Ended, null);
        if (ElsaBrainCellBridgeService.HasProgressEvents(state))
            return (StartLedgerState.Created, null);
        var directive = DesktopStepMailbox.Read(
            state.Properties.TryGetValue(DesktopStepMailbox.DirectiveProperty, out var raw) ? raw : null);
        if (directive is { BookmarkId.Length: > 0 } && directive.Kind != DesktopDirectiveKinds.RetryWait)
            return (StartLedgerState.Created, directive.BookmarkId);
        return (StartLedgerState.Created, null);
    }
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

    /// <summary>Optional test hook invoked before any mark-ended operation.</summary>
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
                return Task.FromResult((existing, false));

            result = new StartLedgerRecord(
                pool, tenantId, runId, seatId, startHash, startDevice, instanceId,
                FirstBookmarkId: null, StartLedgerState.Creating, _time.GetUtcNow(), definitionVersionId);
            _records[key] = result;
            inserted = true;
        }
        AfterCreating?.Invoke(result);
        return Task.FromResult((result, inserted));
    }

    public Task<bool> TryUpdateCreatingAsync(
        string pool, string tenantId, string runId, string? startDevice, string? definitionVersionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var key = (pool, tenantId, runId);
            if (!_records.TryGetValue(key, out var existing) || existing.State != StartLedgerState.Creating)
                return Task.FromResult(false);
            _records[key] = existing with
            {
                StartDevice = startDevice ?? existing.StartDevice,
                DefinitionVersionId = definitionVersionId ?? existing.DefinitionVersionId,
            };
            return Task.FromResult(true);
        }
    }

    public Task<bool> TryMarkCreatedAsync(
        string pool, string tenantId, string runId, string instanceId, string? firstBookmarkId, CancellationToken ct,
        string? startDevice = null, string? definitionVersionId = null)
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
                StartDevice = startDevice ?? existing.StartDevice,
                DefinitionVersionId = definitionVersionId ?? existing.DefinitionVersionId,
                State = StartLedgerState.Created,
            };
            _records[key] = updated;
        }
        AfterCreated?.Invoke(updated);
        return Task.FromResult(true);
    }

    public Task<StartLedgerRecord> TryAdoptAsync(
        string pool, string tenantId, string runId, string seatId, string instanceId,
        string? firstBookmarkId, string state, DateTimeOffset createdAt, string? definitionVersionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var key = (pool, tenantId, runId);
            if (_records.TryGetValue(key, out var existing))
                return Task.FromResult(existing);
            var adopted = new StartLedgerRecord(
                pool, tenantId, runId, seatId, StartHash: null, StartDevice: null,
                instanceId, firstBookmarkId, state, createdAt, definitionVersionId);
            _records[key] = adopted;
            return Task.FromResult(adopted);
        }
    }

    public Task AdoptOrMarkEndedAsync(
        string pool, string tenantId, string runId, string seatId, string instanceId,
        DateTimeOffset createdAt, string? definitionVersionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        BeforeMarkEnded?.Invoke(instanceId);
        lock (_sync)
        {
            var key = (pool, tenantId, runId);
            if (_records.TryGetValue(key, out var existing))
            {
                if (existing.State != StartLedgerState.Ended)
                    _records[key] = existing with { State = StartLedgerState.Ended };
            }
            else
            {
                _records[key] = new StartLedgerRecord(
                    pool, tenantId, runId, seatId, StartHash: null, StartDevice: null,
                    instanceId, FirstBookmarkId: null, StartLedgerState.Ended, createdAt, definitionVersionId);
            }
        }
        return Task.CompletedTask;
    }

    public Task AdoptOrEraseSeatRecordAsync(
        string pool, string tenantId, string runId, string instanceId,
        DateTimeOffset createdAt, string? definitionVersionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var key = (pool, tenantId, runId);
            if (_records.TryGetValue(key, out var existing))
            {
                _records[key] = existing with { SeatId = string.Empty, StartDevice = null, State = StartLedgerState.Ended };
            }
            else
            {
                _records[key] = new StartLedgerRecord(
                    pool, tenantId, runId, SeatId: string.Empty, StartHash: null, StartDevice: null,
                    instanceId, FirstBookmarkId: null, StartLedgerState.Ended, createdAt, definitionVersionId);
            }
        }
        return Task.CompletedTask;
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
/// requiring only <c>SELECT</c>, <c>INSERT</c>, and <c>UPDATE</c> when the table already exists.
/// </summary>
public sealed class PostgresWorkflowStartLedger : IWorkflowStartLedger
{
    public const string DefaultSchema = PostgresRunClaimFence.DefaultSchema;
    public const string TableName = "tamma_brain_start_ledger";
    private const string SchemaLockName = "tamma:brain-cell:start-ledger-schema";
    private const string FinishLockTimeout = "200ms";

    private readonly string _connectionString;
    private readonly string _schema;
    private readonly string _qualifiedTable;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private volatile bool _initialized;
    private volatile string? _failureReason;

    private readonly string _findSql;
    private readonly string _tryCreateSql;
    private readonly string _tryUpdateCreatingSql;
    private readonly string _tryMarkCreatedSql;
    private readonly string _tryAdoptSql;
    private readonly string _adoptOrMarkEndedSql;
    private readonly string _adoptOrEraseSeatSql;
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

        _tryUpdateCreatingSql = $"""
            UPDATE {_qualifiedTable}
            SET start_device = COALESCE(@device, start_device),
                definition_version_id = COALESCE(@defVer, definition_version_id),
                updated_at = NOW()
            WHERE pool = @pool AND tenant_id = @tenant AND run_id = @run
              AND state = '{StartLedgerState.Creating}';
            """;

        _tryMarkCreatedSql = $"""
            UPDATE {_qualifiedTable}
            SET instance_id = @inst,
                first_bookmark_id = @bm,
                start_device = COALESCE(@device, start_device),
                definition_version_id = COALESCE(@defVer, definition_version_id),
                state = '{StartLedgerState.Created}',
                updated_at = NOW()
            WHERE pool = @pool AND tenant_id = @tenant AND run_id = @run
              AND state = '{StartLedgerState.Creating}';
            """;

        _tryAdoptSql = $"""
            INSERT INTO {_qualifiedTable}
                (pool, tenant_id, run_id, seat_id, start_hash, start_device, instance_id,
                 first_bookmark_id, state, created_at, updated_at, definition_version_id)
            VALUES
                (@pool, @tenant, @run, @seat, NULL, NULL, @inst,
                 @bm, @state, @createdAt, NOW(), @defVer)
            ON CONFLICT (pool, tenant_id, run_id) DO NOTHING
            RETURNING pool, tenant_id, run_id, seat_id, start_hash, start_device, instance_id,
                      first_bookmark_id, state, created_at, definition_version_id;
            """;

        _adoptOrMarkEndedSql = $"""
            INSERT INTO {_qualifiedTable}
                (pool, tenant_id, run_id, seat_id, start_hash, start_device, instance_id,
                 first_bookmark_id, state, created_at, updated_at, definition_version_id)
            VALUES
                (@pool, @tenant, @run, @seat, NULL, NULL, @inst,
                 NULL, '{StartLedgerState.Ended}', @createdAt, NOW(), @defVer)
            ON CONFLICT (pool, tenant_id, run_id) DO UPDATE
            SET state = '{StartLedgerState.Ended}',
                updated_at = NOW()
            WHERE {_qualifiedTable}.state <> '{StartLedgerState.Ended}';
            """;

        _adoptOrEraseSeatSql = $"""
            INSERT INTO {_qualifiedTable}
                (pool, tenant_id, run_id, seat_id, start_hash, start_device, instance_id,
                 first_bookmark_id, state, created_at, updated_at, definition_version_id)
            VALUES
                (@pool, @tenant, @run, '', NULL, NULL, @inst,
                 NULL, '{StartLedgerState.Ended}', @createdAt, NOW(), @defVer)
            ON CONFLICT (pool, tenant_id, run_id) DO UPDATE
            SET seat_id = '',
                start_device = NULL,
                state = '{StartLedgerState.Ended}',
                updated_at = NOW();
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

    /// <summary>
    /// Verifies <c>SELECT</c>, <c>INSERT</c>, and <c>UPDATE</c> access inside a rolled-back transaction
    /// without requiring <c>DELETE</c> privilege (start ledger records are never deleted).
    /// </summary>
    private async Task VerifyWriteAccessAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var cmd = new NpgsqlCommand($"""
                SELECT 1 FROM {_qualifiedTable} LIMIT 1;
                INSERT INTO {_qualifiedTable}
                    (pool, tenant_id, run_id, seat_id, instance_id, state)
                VALUES ('__probe__', '__probe__', '__probe__', '', '__probe__', '{StartLedgerState.Creating}')
                ON CONFLICT (pool, tenant_id, run_id) DO UPDATE SET updated_at = NOW();
                UPDATE {_qualifiedTable}
                SET updated_at = NOW()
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

    public async Task<bool> TryUpdateCreatingAsync(
        string pool, string tenantId, string runId, string? startDevice, string? definitionVersionId, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_tryUpdateCreatingSql, conn);
        cmd.Parameters.AddWithValue("pool", pool);
        cmd.Parameters.AddWithValue("tenant", tenantId);
        cmd.Parameters.AddWithValue("run", runId);
        cmd.Parameters.AddWithValue("device", (object?)startDevice ?? DBNull.Value);
        cmd.Parameters.AddWithValue("defVer", (object?)definitionVersionId ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    public async Task<bool> TryMarkCreatedAsync(
        string pool, string tenantId, string runId, string instanceId, string? firstBookmarkId, CancellationToken ct,
        string? startDevice = null, string? definitionVersionId = null)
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
        cmd.Parameters.AddWithValue("device", (object?)startDevice ?? DBNull.Value);
        cmd.Parameters.AddWithValue("defVer", (object?)definitionVersionId ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    public async Task<StartLedgerRecord> TryAdoptAsync(
        string pool, string tenantId, string runId, string seatId, string instanceId,
        string? firstBookmarkId, string state, DateTimeOffset createdAt, string? definitionVersionId, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using (var cmd = new NpgsqlCommand(_tryAdoptSql, conn))
        {
            cmd.Parameters.AddWithValue("pool", pool);
            cmd.Parameters.AddWithValue("tenant", tenantId);
            cmd.Parameters.AddWithValue("run", runId);
            cmd.Parameters.AddWithValue("seat", seatId);
            cmd.Parameters.AddWithValue("inst", instanceId);
            cmd.Parameters.AddWithValue("bm", (object?)firstBookmarkId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("state", state);
            cmd.Parameters.AddWithValue("createdAt", createdAt.UtcDateTime);
            cmd.Parameters.AddWithValue("defVer", (object?)definitionVersionId ?? DBNull.Value);
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
                return ReadRecord(reader);
        }

        await using (var findCmd = new NpgsqlCommand(_findSql, conn))
        {
            findCmd.Parameters.AddWithValue("pool", pool);
            findCmd.Parameters.AddWithValue("tenant", tenantId);
            findCmd.Parameters.AddWithValue("run", runId);
            await using var reader = await findCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
                return ReadRecord(reader);
        }

        throw new InvalidOperationException("Start ledger adoption conflicted without a visible existing row.");
    }

    public async Task AdoptOrMarkEndedAsync(
        string pool, string tenantId, string runId, string seatId, string instanceId,
        DateTimeOffset createdAt, string? definitionVersionId, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_adoptOrMarkEndedSql, conn);
        cmd.Parameters.AddWithValue("pool", pool);
        cmd.Parameters.AddWithValue("tenant", tenantId);
        cmd.Parameters.AddWithValue("run", runId);
        cmd.Parameters.AddWithValue("seat", seatId);
        cmd.Parameters.AddWithValue("inst", instanceId);
        cmd.Parameters.AddWithValue("createdAt", createdAt.UtcDateTime);
        cmd.Parameters.AddWithValue("defVer", (object?)definitionVersionId ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task AdoptOrEraseSeatRecordAsync(
        string pool, string tenantId, string runId, string instanceId,
        DateTimeOffset createdAt, string? definitionVersionId, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_adoptOrEraseSeatSql, conn);
        cmd.Parameters.AddWithValue("pool", pool);
        cmd.Parameters.AddWithValue("tenant", tenantId);
        cmd.Parameters.AddWithValue("run", runId);
        cmd.Parameters.AddWithValue("inst", instanceId);
        cmd.Parameters.AddWithValue("createdAt", createdAt.UtcDateTime);
        cmd.Parameters.AddWithValue("defVer", (object?)definitionVersionId ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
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
    /// Best-effort in-transaction end mark for finishing Brain roots. Uses a short <c>lock_timeout</c>
    /// inside a savepoint (created inside the catch guard) so a normal workflow finish never fails or
    /// stalls on the start ledger; any missed mark is repaired on the next read or retention sweep.
    /// </summary>
    internal async Task MarkEndedInTransactionAsync(
        DbConnection connection, DbTransaction transaction, IReadOnlyCollection<string> instanceIds, CancellationToken ct)
    {
        if (!_initialized || instanceIds.Count == 0 || WorkflowStartLedgerContext.IsSuppressingDeleteEndMark
            || connection is not NpgsqlConnection npgsqlConn
            || transaction is not NpgsqlTransaction npgsqlTx)
            return;

        var sql = $"""
            UPDATE {_qualifiedTable}
            SET state = '{StartLedgerState.Ended}',
                updated_at = NOW()
            WHERE instance_id = ANY(@ids)
              AND state <> '{StartLedgerState.Ended}';
            """;
        await RunBestEffortInSavepointAsync(
            npgsqlConn, npgsqlTx, "tamma_start_ledger_end", sql,
            cmd => cmd.Parameters.AddWithValue("ids", instanceIds.ToArray()), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Best-effort in-transaction end mark for leased Brain instances deleted via direct SQL.
    /// Marks both <c>creating</c> and <c>created</c> records unless replacing a half-made instance.
    /// </summary>
    internal async Task MarkDeletedInstancesEndedInTransactionAsync(
        DbConnection connection, DbTransaction transaction, IReadOnlyList<RunClaimLease> leases, CancellationToken ct)
    {
        if (!_initialized || leases.Count == 0 || WorkflowStartLedgerContext.IsSuppressingDeleteEndMark
            || connection is not NpgsqlConnection npgsqlConn
            || transaction is not NpgsqlTransaction npgsqlTx)
            return;

        var ids = leases.Select(l => l.InstanceId).Distinct(StringComparer.Ordinal).ToArray();
        var sql = $"""
            UPDATE {_qualifiedTable} s
            SET state = '{StartLedgerState.Ended}',
                updated_at = NOW()
            WHERE s.instance_id = ANY(@ids)
              AND s.state <> '{StartLedgerState.Ended}'
              AND NOT EXISTS (
                  SELECT 1 FROM "{_schema}"."WorkflowInstances" w WHERE w."Id" = s.instance_id
              );
            """;
        await RunBestEffortInSavepointAsync(
            npgsqlConn, npgsqlTx, "tamma_start_ledger_del", sql,
            cmd => cmd.Parameters.AddWithValue("ids", ids), ct).ConfigureAwait(false);
    }

    private static async Task RunBestEffortInSavepointAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string savepointName, string sql,
        Action<NpgsqlCommand> bind, CancellationToken ct)
    {
        var savepointCreated = false;
        try
        {
            string? previousLockTimeout;
            await using (var readTimeout = new NpgsqlCommand("SELECT current_setting('lock_timeout')", conn, tx))
                previousLockTimeout = (await readTimeout.ExecuteScalarAsync(ct).ConfigureAwait(false))?.ToString();

            await using (var sp = new NpgsqlCommand($"SAVEPOINT {savepointName}", conn, tx))
                await sp.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            savepointCreated = true;

            await using (var setTimeout = new NpgsqlCommand("SELECT set_config('lock_timeout', @t, true)", conn, tx))
            {
                setTimeout.Parameters.AddWithValue("t", FinishLockTimeout);
                await setTimeout.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var cmd = new NpgsqlCommand(sql, conn, tx))
            {
                bind(cmd);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (previousLockTimeout is not null)
            {
                await using var restore = new NpgsqlCommand("SELECT set_config('lock_timeout', @t, true)", conn, tx);
                restore.Parameters.AddWithValue("t", previousLockTimeout);
                await restore.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using var rel = new NpgsqlCommand($"RELEASE SAVEPOINT {savepointName}", conn, tx);
            await rel.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (savepointCreated)
            {
                try
                {
                    await using var rb = new NpgsqlCommand($"ROLLBACK TO SAVEPOINT {savepointName}", conn, tx);
                    await rb.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            }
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
