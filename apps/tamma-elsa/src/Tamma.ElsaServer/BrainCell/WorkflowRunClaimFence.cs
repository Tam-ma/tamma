using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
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

/// <summary>One active durable claim held by the current async execution flow.</summary>
public sealed record RunClaimLease(
    string InstanceId,
    long Generation,
    CancellationToken LostToken,
    IRunClaimFence Fence);

/// <summary>
/// Durable monotonic per-instance claim fence. Every lock acquisition for
/// <c>workflow-instance:{id}</c> increments the instance's generation; every subsequent
/// state/bookmark/child/event write checks that generation so an older owner whose lock
/// dropped cannot overwrite or duplicate work after a new owner took over.
/// </summary>
public interface IRunClaimFence
{
    Task<long> AcquireAsync(string instanceId, CancellationToken ct);
    Task<bool> IsCurrentAsync(string instanceId, long generation, CancellationToken ct);
}

/// <summary>Ambient stack of active <see cref="RunClaimLease"/>s on the current async flow.</summary>
public static class WorkflowRunClaimContext
{
    private static readonly AsyncLocal<ImmutableStack<RunClaimLease>?> Leases = new();

    public static IReadOnlyList<RunClaimLease> CurrentLeases
        => Leases.Value is { IsEmpty: false } stack ? stack.ToArray() : Array.Empty<RunClaimLease>();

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
    private readonly ConcurrentDictionary<string, long> _generations = new(StringComparer.Ordinal);

    public Task<long> AcquireAsync(string instanceId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var gen = _generations.AddOrUpdate(instanceId, 1, (_, current) => current + 1);
        return Task.FromResult(gen);
    }

    public Task<bool> IsCurrentAsync(string instanceId, long generation, CancellationToken ct)
        => Task.FromResult(_generations.TryGetValue(instanceId, out var current) && current == generation);
}

/// <summary>
/// PostgreSQL durable claim fence stored in <c>public.tamma_brain_run_claims</c> (outside
/// Elsa's <c>"Elsa"</c> schema so Elsa migrations never touch it and older cells ignore it).
///
/// <para>Every EF Core save/delete runs <c>SELECT instance_id, generation FROM
/// public.tamma_brain_run_claims WHERE instance_id = ANY(@ids) ORDER BY instance_id FOR UPDATE</c>
/// inside the exact same PostgreSQL transaction: if another cell bumped the generation first,
/// the write aborts with <see cref="RunClaimLostException"/>; if this write entered its
/// transaction first, a competing cell's generation bump blocks on the row lock until this
/// commit finishes, after which the competing cell reads the committed state.</para>
/// </summary>
public sealed class PostgresRunClaimFence : IRunClaimFence
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS public.tamma_brain_run_claims (
            instance_id TEXT PRIMARY KEY,
            generation  BIGINT NOT NULL DEFAULT 1,
            updated_at  TIMESTAMPTZ NOT NULL DEFAULT NOW()
        );
        """;

    private const string AcquireSql = """
        INSERT INTO public.tamma_brain_run_claims (instance_id, generation, updated_at)
        VALUES (@id, 1, NOW())
        ON CONFLICT (instance_id) DO UPDATE
        SET generation = public.tamma_brain_run_claims.generation + 1,
            updated_at = NOW()
        RETURNING generation;
        """;

    private const string CheckSql = """
        SELECT generation
        FROM public.tamma_brain_run_claims
        WHERE instance_id = @id;
        """;

    private const string LockCheckSql = """
        SELECT instance_id, generation
        FROM public.tamma_brain_run_claims
        WHERE instance_id = ANY(@ids)
        ORDER BY instance_id
        FOR UPDATE;
        """;

    private readonly string _connectionString;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private volatile bool _initialized;

    public PostgresRunClaimFence(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("Connection string is required.", nameof(connectionString));
        _connectionString = connectionString;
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
            await using var cmd = new NpgsqlCommand(CreateTableSql, conn);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            _initialized = true;
        }
        finally
        {
            _initGate.Release();
        }
    }

    public async Task<long> AcquireAsync(string instanceId, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(AcquireSql, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt64(result);
    }

    public async Task<bool> IsCurrentAsync(string instanceId, long generation, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(CheckSql, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is not null and not DBNull && Convert.ToInt64(result) == generation;
    }

    internal static async Task VerifyInTransactionAsync(
        DbConnection connection, DbTransaction transaction, IReadOnlyList<RunClaimLease> leases, CancellationToken ct)
    {
        if (leases.Count == 0) return;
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

        var ids = expected.Keys.OrderBy(id => id, StringComparer.Ordinal).ToArray();
        await using var cmd = new NpgsqlCommand(LockCheckSql, npgsqlConn, npgsqlTx);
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
    }

    internal static void VerifyInTransactionSync(
        DbConnection connection, DbTransaction transaction, IReadOnlyList<RunClaimLease> leases)
        => VerifyInTransactionAsync(connection, transaction, leases, CancellationToken.None).GetAwaiter().GetResult();
}

/// <summary>
/// EF Core <see cref="SaveChangesInterceptor"/> attached to Elsa's management and runtime
/// DbContexts: wraps every fenced <c>SaveChanges</c> in a PostgreSQL transaction and locks
/// <c>public.tamma_brain_run_claims ... FOR UPDATE</c> inside that same transaction before
/// any row is written.
/// </summary>
public sealed class RunClaimFencingSaveChangesInterceptor : SaveChangesInterceptor
{
    private readonly ConditionalWeakTable<DbContext, IDbContextTransaction> _ownedTransactions = new();

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        var leases = WorkflowRunClaimContext.CurrentLeases;
        if (leases.Count == 0 || eventData.Context is not { } db) return result;
        if (!db.ChangeTracker.HasChanges()) return result;

        IDbContextTransaction? owned = null;
        if (db.Database.CurrentTransaction is null)
        {
            owned = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            _ownedTransactions.AddOrUpdate(db, owned);
        }

        try
        {
            var tx = (db.Database.CurrentTransaction ?? owned)!.GetDbTransaction();
            await PostgresRunClaimFence.VerifyInTransactionAsync(tx.Connection!, tx, leases, cancellationToken)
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

    public override async Task SaveChangesFailedAsync(
        DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } db && _ownedTransactions.TryGetValue(db, out var owned) && _ownedTransactions.Remove(db))
        {
            try { await owned.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            await owned.DisposeAsync().ConfigureAwait(false);
        }
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData)
        => SaveChangesFailedAsync(eventData, CancellationToken.None).GetAwaiter().GetResult();
}

/// <summary>
/// EF Core <see cref="DbCommandInterceptor"/> covering direct SQL mutations that bypass
/// <c>SaveChanges</c> (specifically <c>ExecuteDeleteAsync</c> on <c>"Elsa"."Bookmarks"</c>
/// and <c>ExecuteUpdateAsync</c> on <c>"Elsa"."WorkflowInstances"</c>): checks
/// <c>public.tamma_brain_run_claims ... FOR UPDATE</c> inside the same PostgreSQL transaction.
/// </summary>
public sealed class RunClaimFencingCommandInterceptor : DbCommandInterceptor
{
    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        var leases = WorkflowRunClaimContext.CurrentLeases;
        if (leases.Count == 0 || !IsFencedMutation(command.CommandText)) return result;

        var conn = command.Connection!;
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        if (command.Transaction is not null)
        {
            await PostgresRunClaimFence.VerifyInTransactionAsync(conn, command.Transaction, leases, cancellationToken)
                .ConfigureAwait(false);
            return result;
        }

        await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await PostgresRunClaimFence.VerifyInTransactionAsync(conn, tx, leases, cancellationToken)
                .ConfigureAwait(false);
            command.Transaction = tx;
            var rows = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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
        return !sql.Contains("tamma_brain_run_claims", StringComparison.OrdinalIgnoreCase);
    }
}
