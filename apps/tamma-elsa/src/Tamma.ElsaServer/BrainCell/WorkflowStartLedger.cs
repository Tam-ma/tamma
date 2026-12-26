using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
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
/// Durable record of a brain-cell run start and its current device ownership. Stores no request
/// text, prompts, or raw device ids: only the identity key, hashes/tags, instance id, first
/// directive bookmark id, negotiated capabilities/protocol version, monotonic <see cref="OwnerSince"/>,
/// and lifecycle state. Seat erasure deletes the seat's rows; ended rows are pruned after the
/// configured retention window counted from <see cref="EndedAt"/>.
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
    string? DefinitionVersionId = null,
    IReadOnlyList<string>? Capabilities = null,
    string? ProtocolVersion = null,
    long OwnerSince = 0,
    DateTimeOffset? EndedAt = null);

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
    /// Inserts a new record in state <see cref="StartLedgerState.Creating"/> with <c>owner_since = 0</c>
    /// when none exists for (<paramref name="pool"/>, <paramref name="tenantId"/>, <paramref name="runId"/>).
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
        IReadOnlyList<string>? capabilities,
        string? protocolVersion,
        CancellationToken ct);

    /// <summary>
    /// Updates <paramref name="startDevice"/>, <paramref name="definitionVersionId"/>,
    /// <paramref name="capabilities"/>, and/or <paramref name="protocolVersion"/> on a record that
    /// is still in state <see cref="StartLedgerState.Creating"/>.
    /// </summary>
    Task<bool> TryUpdateCreatingAsync(
        string pool,
        string tenantId,
        string runId,
        string? startDevice,
        string? definitionVersionId,
        CancellationToken ct,
        IReadOnlyList<string>? capabilities = null,
        string? protocolVersion = null);

    /// <summary>
    /// Transitions a record from <see cref="StartLedgerState.Creating"/> to <see cref="StartLedgerState.Created"/>,
    /// storing <paramref name="instanceId"/>, <paramref name="firstBookmarkId"/>, and optionally updating
    /// <paramref name="startDevice"/>, <paramref name="definitionVersionId"/>, <paramref name="capabilities"/>,
    /// and <paramref name="protocolVersion"/> in the same atomic write.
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
        string? definitionVersionId = null,
        IReadOnlyList<string>? capabilities = null,
        string? protocolVersion = null);

    /// <summary>
    /// Atomically updates <c>start_device</c> (when provided) and raises <c>owner_since</c> to
    /// <c>GREATEST(nowMs, old + 1, gatewayOwnerSince + 1)</c> in one database transaction under
    /// the run's instance lock. Also transitions <c>creating -> created</c> if needed. Returns the
    /// updated record, or <c>null</c> when missing or already <c>ended</c>.
    /// </summary>
    Task<StartLedgerRecord?> AdvanceOwnershipAsync(
        string pool,
        string tenantId,
        string runId,
        string? startDevice,
        long nowMs,
        long? gatewayOwnerSince,
        string? firstBookmarkId,
        CancellationToken ct);

    /// <summary>
    /// Adopts a pre-ledger root run into the ledger (with <c>start_hash = NULL</c>) when no record
    /// exists yet, preserving <paramref name="createdAt"/> and returning the current record.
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
        CancellationToken ct,
        IReadOnlyList<string>? capabilities = null,
        string? protocolVersion = null,
        string? startDevice = null,
        long ownerSince = 0);

    /// <summary>
    /// Atomically adopts a pre-ledger root run directly as <see cref="StartLedgerState.Ended"/> or
    /// transitions an existing <c>creating</c>/<c>created</c> record to <c>ended</c>, preserving
    /// <c>created_at</c> and stamping <c>ended_at</c> once.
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

    /// <summary>Marks every record matching <paramref name="instanceId"/> as <see cref="StartLedgerState.Ended"/>.</summary>
    Task MarkEndedByInstanceIdAsync(string instanceId, CancellationToken ct);

    /// <summary>Marks every record matching any id in <paramref name="instanceIds"/> as <see cref="StartLedgerState.Ended"/>.</summary>
    Task MarkEndedByInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct);

    /// <summary>Marks the record for (<paramref name="pool"/>, <paramref name="tenantId"/>, <paramref name="runId"/>) as <see cref="StartLedgerState.Ended"/>.</summary>
    Task MarkEndedAsync(string pool, string tenantId, string runId, CancellationToken ct);

    /// <summary>Seat erasure: deletes start records matching any id in <paramref name="instanceIds"/>.</summary>
    Task DeleteSeatRecordsByInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct);

    /// <summary>Seat erasure: deletes all remaining start records owned by (<paramref name="pool"/>, <paramref name="tenantId"/>, <paramref name="seatId"/>).</summary>
    Task DeleteSeatRecordsAsync(string pool, string tenantId, string seatId, CancellationToken ct);

    /// <summary>
    /// Retention clean-up: deletes up to <paramref name="batchSize"/> start records whose state is
    /// <see cref="StartLedgerState.Ended"/> and whose <c>ended_at</c> is strictly before
    /// <paramref name="endedBefore"/>. Open (<c>creating</c>/<c>created</c>) records are never deleted.
    /// Safe when called concurrently on multiple cells.
    /// </summary>
    Task<int> PruneEndedRecordsAsync(DateTimeOffset endedBefore, int batchSize, CancellationToken ct);
}

/// <summary>
/// Bounded, repeatable startup adoption of pre-ledger Brain root workflow instances into
/// <see cref="IWorkflowStartLedger"/>. Runs not reached during startup are also adopted on every
/// touch (start, continue, cancel, finish, retention) before any deletion.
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
                var caps = ElsaBrainCellBridgeService.ExtractCapabilitiesFromState(state);
                var proto = ElsaBrainCellBridgeService.PropString(state, ElsaBrainCellBridgeService.PropProtocolVersion);
                try
                {
                    await ledger.TryAdoptAsync(
                        poolWire, tenantId, runId, seatId, inst.Id, firstBm, ledgerState,
                        inst.CreatedAt, inst.DefinitionVersionId, ct,
                        capabilities: caps, protocolVersion: proto).ConfigureAwait(false);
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

    internal static long ComputeNextOwnerSince(long nowMs, long currentOwnerSince, long? gatewayOwnerSince)
    {
        var next = currentOwnerSince == long.MaxValue ? long.MaxValue : currentOwnerSince + 1;
        if (nowMs > next) next = nowMs;
        if (gatewayOwnerSince is { } gw)
        {
            var gwNext = gw == long.MaxValue ? long.MaxValue : gw + 1;
            if (gwNext > next) next = gwNext;
        }
        return next;
    }

    internal static string? SerializeCapabilities(IReadOnlyList<string>? capabilities)
        => capabilities is null ? null : JsonSerializer.Serialize(capabilities);

    internal static IReadOnlyList<string>? DeserializeCapabilities(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<List<string>>(json); }
        catch (JsonException) { return null; }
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
        string? startHash, string? startDevice, string instanceId, string? definitionVersionId,
        IReadOnlyList<string>? capabilities, string? protocolVersion, CancellationToken ct)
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
                FirstBookmarkId: null, StartLedgerState.Creating, _time.GetUtcNow(), definitionVersionId,
                Capabilities: capabilities is null ? null : capabilities.ToList(),
                ProtocolVersion: protocolVersion,
                OwnerSince: 0,
                EndedAt: null);
            _records[key] = result;
            inserted = true;
        }
        AfterCreating?.Invoke(result);
        return Task.FromResult((result, inserted));
    }

    public Task<bool> TryUpdateCreatingAsync(
        string pool, string tenantId, string runId, string? startDevice, string? definitionVersionId,
        CancellationToken ct, IReadOnlyList<string>? capabilities = null, string? protocolVersion = null)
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
                Capabilities = capabilities is null ? existing.Capabilities : capabilities.ToList(),
                ProtocolVersion = protocolVersion ?? existing.ProtocolVersion,
            };
            return Task.FromResult(true);
        }
    }

    public Task<bool> TryMarkCreatedAsync(
        string pool, string tenantId, string runId, string instanceId, string? firstBookmarkId, CancellationToken ct,
        string? startDevice = null, string? definitionVersionId = null,
        IReadOnlyList<string>? capabilities = null, string? protocolVersion = null)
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
                Capabilities = capabilities is null ? existing.Capabilities : capabilities.ToList(),
                ProtocolVersion = protocolVersion ?? existing.ProtocolVersion,
                State = StartLedgerState.Created,
            };
            _records[key] = updated;
        }
        AfterCreated?.Invoke(updated);
        return Task.FromResult(true);
    }

    public Task<StartLedgerRecord?> AdvanceOwnershipAsync(
        string pool, string tenantId, string runId, string? startDevice,
        long nowMs, long? gatewayOwnerSince, string? firstBookmarkId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var key = (pool, tenantId, runId);
            if (!_records.TryGetValue(key, out var existing) || existing.State == StartLedgerState.Ended)
                return Task.FromResult<StartLedgerRecord?>(null);

            var nextOwnerSince = WorkflowStartLedgerAdoption.ComputeNextOwnerSince(nowMs, existing.OwnerSince, gatewayOwnerSince);
            var updated = existing with
            {
                StartDevice = startDevice ?? existing.StartDevice,
                OwnerSince = nextOwnerSince,
                State = existing.State == StartLedgerState.Creating ? StartLedgerState.Created : existing.State,
                FirstBookmarkId = existing.State == StartLedgerState.Creating
                    ? (existing.FirstBookmarkId ?? firstBookmarkId)
                    : existing.FirstBookmarkId,
            };
            _records[key] = updated;
            return Task.FromResult<StartLedgerRecord?>(updated);
        }
    }

    public Task<StartLedgerRecord> TryAdoptAsync(
        string pool, string tenantId, string runId, string seatId, string instanceId,
        string? firstBookmarkId, string state, DateTimeOffset createdAt, string? definitionVersionId, CancellationToken ct,
        IReadOnlyList<string>? capabilities = null, string? protocolVersion = null,
        string? startDevice = null, long ownerSince = 0)
    {
        ct.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var key = (pool, tenantId, runId);
            if (_records.TryGetValue(key, out var existing))
                return Task.FromResult(existing);
            var adopted = new StartLedgerRecord(
                pool, tenantId, runId, seatId, StartHash: null, StartDevice: startDevice,
                instanceId, firstBookmarkId, state, createdAt, definitionVersionId,
                Capabilities: capabilities is null ? null : capabilities.ToList(),
                ProtocolVersion: protocolVersion,
                OwnerSince: ownerSince,
                EndedAt: state == StartLedgerState.Ended ? _time.GetUtcNow() : null);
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
            var now = _time.GetUtcNow();
            var key = (pool, tenantId, runId);
            if (_records.TryGetValue(key, out var existing))
            {
                if (existing.State != StartLedgerState.Ended)
                    _records[key] = existing with { State = StartLedgerState.Ended, EndedAt = existing.EndedAt ?? now };
            }
            else
            {
                _records[key] = new StartLedgerRecord(
                    pool, tenantId, runId, seatId, StartHash: null, StartDevice: null,
                    instanceId, FirstBookmarkId: null, StartLedgerState.Ended, createdAt, definitionVersionId,
                    EndedAt: now);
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
            var now = _time.GetUtcNow();
            foreach (var (key, rec) in _records.ToArray())
            {
                if (set.Contains(rec.InstanceId) && rec.State != StartLedgerState.Ended)
                    _records[key] = rec with { State = StartLedgerState.Ended, EndedAt = rec.EndedAt ?? now };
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
                _records[key] = rec with { State = StartLedgerState.Ended, EndedAt = rec.EndedAt ?? _time.GetUtcNow() };
        }
        return Task.CompletedTask;
    }

    public Task DeleteSeatRecordsByInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (instanceIds.Count == 0) return Task.CompletedTask;
        var set = instanceIds.ToHashSet(StringComparer.Ordinal);
        lock (_sync)
        {
            foreach (var (key, rec) in _records.ToArray())
            {
                if (set.Contains(rec.InstanceId))
                    _records.TryRemove(key, out _);
            }
        }
        return Task.CompletedTask;
    }

    public Task DeleteSeatRecordsAsync(string pool, string tenantId, string seatId, CancellationToken ct)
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
                    _records.TryRemove(key, out _);
                }
            }
        }
        return Task.CompletedTask;
    }

    public Task<int> PruneEndedRecordsAsync(DateTimeOffset endedBefore, int batchSize, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (batchSize <= 0) return Task.FromResult(0);
        var removed = 0;
        lock (_sync)
        {
            var expired = _records
                .Where(kv => kv.Value.State == StartLedgerState.Ended
                             && kv.Value.EndedAt is { } endedAt
                             && endedAt < endedBefore)
                .OrderBy(kv => kv.Value.EndedAt)
                .Take(batchSize)
                .ToList();
            foreach (var kv in expired)
            {
                if (_records.TryRemove(kv.Key, out _))
                    removed++;
            }
        }
        return Task.FromResult(removed);
    }
}

/// <summary>
/// PostgreSQL-backed durable start ledger (<c>"Elsa"."tamma_brain_start_ledger"</c>).
/// Created once at startup under a cross-cell PostgreSQL advisory lock (no Elsa EF migration),
/// requiring <c>SELECT</c>, <c>INSERT</c>, <c>UPDATE</c>, and <c>DELETE</c> once created.
/// </summary>
public sealed class PostgresWorkflowStartLedger : IWorkflowStartLedger
{
    public const string DefaultSchema = PostgresRunClaimFence.DefaultSchema;
    public const string TableName = "tamma_brain_start_ledger";
    public const string EndedAtIndexName = "ix_tamma_brain_start_ledger_ended_at";
    private const string SchemaLockName = "tamma:brain-cell:start-ledger-schema";
    private const string FinishLockTimeout = "200ms";

    private const string SelectColumns =
        "pool, tenant_id, run_id, seat_id, start_hash, start_device, instance_id, " +
        "first_bookmark_id, state, created_at, definition_version_id, " +
        "capabilities_json, protocol_version, owner_since, ended_at";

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
    private readonly string _advanceOwnershipSql;
    private readonly string _tryAdoptSql;
    private readonly string _adoptOrMarkEndedSql;
    private readonly string _markEndedByIdsSql;
    private readonly string _markEndedKeySql;
    private readonly string _deleteByIdsSql;
    private readonly string _deleteBySeatSql;
    private readonly string _pruneEndedSql;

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
            SELECT {SelectColumns}
            FROM {_qualifiedTable}
            WHERE pool = @pool AND tenant_id = @tenant AND run_id = @run;
            """;

        _tryCreateSql = $"""
            INSERT INTO {_qualifiedTable}
                (pool, tenant_id, run_id, seat_id, start_hash, start_device, instance_id,
                 first_bookmark_id, state, created_at, updated_at, definition_version_id,
                 capabilities_json, protocol_version, owner_since, ended_at)
            VALUES
                (@pool, @tenant, @run, @seat, @hash, @device, @inst,
                 NULL, '{StartLedgerState.Creating}', NOW(), NOW(), @defVer,
                 @caps, @proto, 0, NULL)
            ON CONFLICT (pool, tenant_id, run_id) DO NOTHING
            RETURNING {SelectColumns};
            """;

        _tryUpdateCreatingSql = $"""
            UPDATE {_qualifiedTable}
            SET start_device = COALESCE(@device, start_device),
                definition_version_id = COALESCE(@defVer, definition_version_id),
                capabilities_json = COALESCE(@caps, capabilities_json),
                protocol_version = COALESCE(@proto, protocol_version),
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
                capabilities_json = COALESCE(@caps, capabilities_json),
                protocol_version = COALESCE(@proto, protocol_version),
                state = '{StartLedgerState.Created}',
                updated_at = NOW()
            WHERE pool = @pool AND tenant_id = @tenant AND run_id = @run
              AND state = '{StartLedgerState.Creating}';
            """;

        _advanceOwnershipSql = $"""
            UPDATE {_qualifiedTable}
            SET start_device = COALESCE(@device, start_device),
                owner_since = GREATEST(@nowMs, owner_since + 1, @gwSincePlusOne),
                state = CASE WHEN state = '{StartLedgerState.Creating}' THEN '{StartLedgerState.Created}' ELSE state END,
                first_bookmark_id = CASE WHEN state = '{StartLedgerState.Creating}' THEN COALESCE(first_bookmark_id, @firstBm) ELSE first_bookmark_id END,
                updated_at = NOW()
            WHERE pool = @pool AND tenant_id = @tenant AND run_id = @run
              AND state <> '{StartLedgerState.Ended}'
            RETURNING {SelectColumns};
            """;

        _tryAdoptSql = $"""
            INSERT INTO {_qualifiedTable}
                (pool, tenant_id, run_id, seat_id, start_hash, start_device, instance_id,
                 first_bookmark_id, state, created_at, updated_at, definition_version_id,
                 capabilities_json, protocol_version, owner_since, ended_at)
            VALUES
                (@pool, @tenant, @run, @seat, NULL, @device, @inst,
                 @bm, @state, @createdAt, NOW(), @defVer,
                 @caps, @proto, @ownerSince, CASE WHEN @state = '{StartLedgerState.Ended}' THEN NOW() ELSE NULL END)
            ON CONFLICT (pool, tenant_id, run_id) DO NOTHING
            RETURNING {SelectColumns};
            """;

        _adoptOrMarkEndedSql = $"""
            INSERT INTO {_qualifiedTable}
                (pool, tenant_id, run_id, seat_id, start_hash, start_device, instance_id,
                 first_bookmark_id, state, created_at, updated_at, definition_version_id,
                 capabilities_json, protocol_version, owner_since, ended_at)
            VALUES
                (@pool, @tenant, @run, @seat, NULL, NULL, @inst,
                 NULL, '{StartLedgerState.Ended}', @createdAt, NOW(), @defVer,
                 NULL, NULL, 0, NOW())
            ON CONFLICT (pool, tenant_id, run_id) DO UPDATE
            SET state = '{StartLedgerState.Ended}',
                ended_at = COALESCE({_qualifiedTable}.ended_at, NOW()),
                updated_at = NOW()
            WHERE {_qualifiedTable}.state <> '{StartLedgerState.Ended}';
            """;

        _markEndedByIdsSql = $"""
            UPDATE {_qualifiedTable}
            SET state = '{StartLedgerState.Ended}',
                ended_at = COALESCE(ended_at, NOW()),
                updated_at = NOW()
            WHERE instance_id = ANY(@ids)
              AND state <> '{StartLedgerState.Ended}';
            """;

        _markEndedKeySql = $"""
            UPDATE {_qualifiedTable}
            SET state = '{StartLedgerState.Ended}',
                ended_at = COALESCE(ended_at, NOW()),
                updated_at = NOW()
            WHERE pool = @pool AND tenant_id = @tenant AND run_id = @run
              AND state <> '{StartLedgerState.Ended}';
            """;

        _deleteByIdsSql = $"""
            DELETE FROM {_qualifiedTable}
            WHERE instance_id = ANY(@ids);
            """;

        _deleteBySeatSql = $"""
            DELETE FROM {_qualifiedTable}
            WHERE pool = @pool AND tenant_id = @tenant AND seat_id = @seat;
            """;

        _pruneEndedSql = $"""
            DELETE FROM {_qualifiedTable}
            WHERE ctid IN (
                SELECT ctid
                FROM {_qualifiedTable}
                WHERE state = '{StartLedgerState.Ended}'
                  AND ended_at IS NOT NULL
                  AND ended_at < @endedBefore
                ORDER BY ended_at ASC
                LIMIT @batchSize
                FOR UPDATE SKIP LOCKED
            );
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
                        capabilities_json     TEXT NULL,
                        protocol_version      TEXT NULL,
                        owner_since           BIGINT NOT NULL DEFAULT 0,
                        ended_at              TIMESTAMPTZ NULL,
                        PRIMARY KEY (pool, tenant_id, run_id)
                    );
                    ALTER TABLE {_qualifiedTable} ADD COLUMN IF NOT EXISTS capabilities_json TEXT NULL;
                    ALTER TABLE {_qualifiedTable} ADD COLUMN IF NOT EXISTS protocol_version TEXT NULL;
                    ALTER TABLE {_qualifiedTable} ADD COLUMN IF NOT EXISTS owner_since BIGINT NOT NULL DEFAULT 0;
                    ALTER TABLE {_qualifiedTable} ADD COLUMN IF NOT EXISTS ended_at TIMESTAMPTZ NULL;
                    CREATE INDEX IF NOT EXISTS ix_tamma_brain_start_ledger_instance_id
                        ON {_qualifiedTable} (instance_id);
                    CREATE INDEX IF NOT EXISTS ix_tamma_brain_start_ledger_seat
                        ON {_qualifiedTable} (pool, tenant_id, seat_id)
                        WHERE seat_id <> '';
                    CREATE INDEX IF NOT EXISTS {EndedAtIndexName}
                        ON {_qualifiedTable} (ended_at)
                        WHERE state = '{StartLedgerState.Ended}' AND ended_at IS NOT NULL;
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
            SELECT (
                SELECT COUNT(*) = 16
                FROM information_schema.columns
                WHERE table_schema = @schema
                  AND table_name = @table
                  AND column_name IN (
                      'pool', 'tenant_id', 'run_id', 'seat_id', 'start_hash', 'start_device',
                      'instance_id', 'first_bookmark_id', 'state', 'created_at', 'updated_at',
                      'definition_version_id', 'capabilities_json', 'protocol_version',
                      'owner_since', 'ended_at'
                  )
            ) AND EXISTS (
                SELECT 1
                FROM pg_indexes
                WHERE schemaname = @schema
                  AND tablename = @table
                  AND indexname = @idx
            );
            """, conn);
        cmd.Parameters.AddWithValue("schema", _schema);
        cmd.Parameters.AddWithValue("table", TableName);
        cmd.Parameters.AddWithValue("idx", EndedAtIndexName);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }

    /// <summary>
    /// Verifies <c>SELECT</c>, <c>INSERT</c>, <c>UPDATE</c>, and <c>DELETE</c> access inside a
    /// rolled-back transaction without requiring <c>CREATE</c> privilege once created.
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
        string? startHash, string? startDevice, string instanceId, string? definitionVersionId,
        IReadOnlyList<string>? capabilities, string? protocolVersion, CancellationToken ct)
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
            cmd.Parameters.AddWithValue("caps", (object?)WorkflowStartLedgerAdoption.SerializeCapabilities(capabilities) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("proto", (object?)protocolVersion ?? DBNull.Value);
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
        string pool, string tenantId, string runId, string? startDevice, string? definitionVersionId,
        CancellationToken ct, IReadOnlyList<string>? capabilities = null, string? protocolVersion = null)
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
        cmd.Parameters.AddWithValue("caps", (object?)WorkflowStartLedgerAdoption.SerializeCapabilities(capabilities) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("proto", (object?)protocolVersion ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    public async Task<bool> TryMarkCreatedAsync(
        string pool, string tenantId, string runId, string instanceId, string? firstBookmarkId, CancellationToken ct,
        string? startDevice = null, string? definitionVersionId = null,
        IReadOnlyList<string>? capabilities = null, string? protocolVersion = null)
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
        cmd.Parameters.AddWithValue("caps", (object?)WorkflowStartLedgerAdoption.SerializeCapabilities(capabilities) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("proto", (object?)protocolVersion ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    public async Task<StartLedgerRecord?> AdvanceOwnershipAsync(
        string pool, string tenantId, string runId, string? startDevice,
        long nowMs, long? gatewayOwnerSince, string? firstBookmarkId, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_advanceOwnershipSql, conn);
        cmd.Parameters.AddWithValue("pool", pool);
        cmd.Parameters.AddWithValue("tenant", tenantId);
        cmd.Parameters.AddWithValue("run", runId);
        cmd.Parameters.AddWithValue("device", (object?)startDevice ?? DBNull.Value);
        cmd.Parameters.AddWithValue("nowMs", nowMs);
        var gwPlusOne = gatewayOwnerSince is { } gw
            ? (gw == long.MaxValue ? long.MaxValue : gw + 1)
            : 0L;
        cmd.Parameters.AddWithValue("gwSincePlusOne", gwPlusOne);
        cmd.Parameters.AddWithValue("firstBm", (object?)firstBookmarkId ?? DBNull.Value);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadRecord(reader) : null;
    }

    public async Task<StartLedgerRecord> TryAdoptAsync(
        string pool, string tenantId, string runId, string seatId, string instanceId,
        string? firstBookmarkId, string state, DateTimeOffset createdAt, string? definitionVersionId, CancellationToken ct,
        IReadOnlyList<string>? capabilities = null, string? protocolVersion = null,
        string? startDevice = null, long ownerSince = 0)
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
            cmd.Parameters.AddWithValue("device", (object?)startDevice ?? DBNull.Value);
            cmd.Parameters.AddWithValue("inst", instanceId);
            cmd.Parameters.AddWithValue("bm", (object?)firstBookmarkId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("state", state);
            cmd.Parameters.AddWithValue("createdAt", createdAt.UtcDateTime);
            cmd.Parameters.AddWithValue("defVer", (object?)definitionVersionId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("caps", (object?)WorkflowStartLedgerAdoption.SerializeCapabilities(capabilities) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("proto", (object?)protocolVersion ?? DBNull.Value);
            cmd.Parameters.AddWithValue("ownerSince", ownerSince);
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

    public async Task DeleteSeatRecordsByInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
    {
        if (instanceIds.Count == 0) return;
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_deleteByIdsSql, conn);
        cmd.Parameters.AddWithValue("ids", instanceIds.ToArray());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteSeatRecordsAsync(string pool, string tenantId, string seatId, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_deleteBySeatSql, conn);
        cmd.Parameters.AddWithValue("pool", pool);
        cmd.Parameters.AddWithValue("tenant", tenantId);
        cmd.Parameters.AddWithValue("seat", seatId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<int> PruneEndedRecordsAsync(DateTimeOffset endedBefore, int batchSize, CancellationToken ct)
    {
        if (batchSize <= 0) return 0;
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(_pruneEndedSql, conn);
        cmd.Parameters.AddWithValue("endedBefore", endedBefore.UtcDateTime);
        cmd.Parameters.AddWithValue("batchSize", batchSize);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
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
                ended_at = COALESCE(ended_at, NOW()),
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
                ended_at = COALESCE(s.ended_at, NOW()),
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
        DefinitionVersionId: reader.IsDBNull(10) ? null : reader.GetString(10),
        Capabilities: reader.IsDBNull(11) ? null : WorkflowStartLedgerAdoption.DeserializeCapabilities(reader.GetString(11)),
        ProtocolVersion: reader.IsDBNull(12) ? null : reader.GetString(12),
        OwnerSince: reader.GetInt64(13),
        EndedAt: reader.IsDBNull(14) ? null : reader.GetFieldValue<DateTimeOffset>(14));
}
