using System.Collections.Concurrent;
using System.Data;
using Npgsql;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Per-seat shared/exclusive exclusion between <c>StartAsync</c> (shared: concurrent starts for the
/// same seat do not block each other) and <see cref="BrainCellSeatEraser"/> (exclusive: blocks starts
/// while erasing instances and start-ledger records, including records without an instance).
/// Lock order: seat lock -> start lock -> instance lock (parent -> child).
/// </summary>
public interface IBrainCellSeatLock
{
    Task<IAsyncDisposable> AcquireSharedAsync(CellPool pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct);
    Task<IAsyncDisposable> AcquireExclusiveAsync(CellPool pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct);
}

/// <summary>In-process reader-writer seat lock for single-process tests without PostgreSQL.</summary>
public sealed class InMemoryBrainCellSeatLock : IBrainCellSeatLock
{
    private readonly ConcurrentDictionary<string, SeatGate> _gates = new(StringComparer.Ordinal);

    private static string Key(CellPool pool, string tenantId, string seatId)
        => $"tamma:brain-cell:seat:{pool.ToWire()}:{tenantId.Length}:{tenantId}:{seatId}";

    public Task<IAsyncDisposable> AcquireSharedAsync(CellPool pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct)
        => _gates.GetOrAdd(Key(pool, tenantId, seatId), _ => new SeatGate()).AcquireSharedAsync(timeout, ct);

    public Task<IAsyncDisposable> AcquireExclusiveAsync(CellPool pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct)
        => _gates.GetOrAdd(Key(pool, tenantId, seatId), _ => new SeatGate()).AcquireExclusiveAsync(timeout, ct);

    private sealed class SeatGate
    {
        private readonly object _sync = new();
        private int _readers;
        private bool _writerActive;
        private int _waitingWriters;
        private readonly Queue<TaskCompletionSource<bool>> _readerWaiters = new();
        private readonly Queue<TaskCompletionSource<bool>> _writerWaiters = new();

        public async Task<IAsyncDisposable> AcquireSharedAsync(TimeSpan timeout, CancellationToken ct)
        {
            TaskCompletionSource<bool>? waiter = null;
            lock (_sync)
            {
                if (!_writerActive && _waitingWriters == 0)
                {
                    _readers++;
                    return new SharedHandle(this);
                }
                waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _readerWaiters.Enqueue(waiter);
            }

            try
            {
                await waiter.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
                return new SharedHandle(this);
            }
            catch
            {
                if (waiter.Task.IsCompletedSuccessfully)
                    ReleaseShared();
                throw;
            }
        }

        public async Task<IAsyncDisposable> AcquireExclusiveAsync(TimeSpan timeout, CancellationToken ct)
        {
            TaskCompletionSource<bool>? waiter = null;
            lock (_sync)
            {
                if (!_writerActive && _readers == 0)
                {
                    _writerActive = true;
                    return new ExclusiveHandle(this);
                }
                _waitingWriters++;
                waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _writerWaiters.Enqueue(waiter);
            }

            try
            {
                await waiter.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
                return new ExclusiveHandle(this);
            }
            catch
            {
                var releaseWriter = false;
                lock (_sync)
                {
                    if (waiter.Task.IsCompletedSuccessfully)
                    {
                        releaseWriter = true;
                    }
                    else if (_waitingWriters > 0)
                    {
                        _waitingWriters--;
                        WakeNextLocked();
                    }
                }
                if (releaseWriter) ReleaseExclusive();
                throw;
            }
        }

        private void ReleaseShared()
        {
            lock (_sync)
            {
                if (_readers > 0) _readers--;
                if (_readers == 0) WakeNextLocked();
            }
        }

        private void ReleaseExclusive()
        {
            lock (_sync)
            {
                _writerActive = false;
                WakeNextLocked();
            }
        }

        private void WakeNextLocked()
        {
            if (_writerActive) return;
            while (_writerWaiters.Count > 0)
            {
                var nextWriter = _writerWaiters.Dequeue();
                if (_waitingWriters > 0) _waitingWriters--;
                if (_readers == 0 && nextWriter.TrySetResult(true))
                {
                    _writerActive = true;
                    return;
                }
            }
            if (_waitingWriters == 0)
            {
                while (_readerWaiters.Count > 0)
                {
                    var nextReader = _readerWaiters.Dequeue();
                    if (nextReader.TrySetResult(true))
                        _readers++;
                }
            }
        }

        private sealed class SharedHandle(SeatGate gate) : IAsyncDisposable
        {
            private int _released;
            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0) gate.ReleaseShared();
                return ValueTask.CompletedTask;
            }
        }

        private sealed class ExclusiveHandle(SeatGate gate) : IAsyncDisposable
        {
            private int _released;
            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0) gate.ReleaseExclusive();
                return ValueTask.CompletedTask;
            }
        }
    }
}

/// <summary>PostgreSQL session advisory shared/exclusive per-seat lock shared across cells in a pool.</summary>
public sealed class PostgresBrainCellSeatLock(string connectionString) : IBrainCellSeatLock
{
    public Task<IAsyncDisposable> AcquireSharedAsync(CellPool pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct)
        => AcquireAsync(pool, tenantId, seatId, shared: true, timeout, ct);

    public Task<IAsyncDisposable> AcquireExclusiveAsync(CellPool pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct)
        => AcquireAsync(pool, tenantId, seatId, shared: false, timeout, ct);

    private async Task<IAsyncDisposable> AcquireAsync(
        CellPool pool, string tenantId, string seatId, bool shared, TimeSpan timeout, CancellationToken ct)
    {
        var key = PostgresAdvisoryDistributedLockProvider.ComputeAdvisoryKey(
            $"tamma:brain-cell:seat:{pool.ToWire()}:{tenantId.Length}:{tenantId}:{seatId}");
        var tryFn = shared ? "pg_try_advisory_lock_shared" : "pg_try_advisory_lock";
        var unlockFn = shared ? "pg_advisory_unlock_shared" : "pg_advisory_unlock";

        var conn = new NpgsqlConnection(connectionString);
        try
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
            var deadline = DateTimeOffset.UtcNow + (timeout > TimeSpan.Zero ? timeout : TimeSpan.FromSeconds(2));
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                await using (var cmd = new NpgsqlCommand($"SELECT {tryFn}(@k)", conn))
                {
                    cmd.Parameters.AddWithValue("k", key);
                    if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true)
                        return new PgSeatLockHandle(conn, unlockFn, key);
                }

                if (DateTimeOffset.UtcNow >= deadline)
                    throw new TimeoutException($"Timed out acquiring {(shared ? "shared" : "exclusive")} seat lock.");

                await Task.Delay(TimeSpan.FromMilliseconds(25), ct).ConfigureAwait(false);
            }
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class PgSeatLockHandle(NpgsqlConnection conn, string unlockFn, long key) : IAsyncDisposable
    {
        private int _disposed;
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                if (conn.State == ConnectionState.Open)
                {
                    await using var cmd = new NpgsqlCommand($"SELECT {unlockFn}(@k)", conn);
                    cmd.Parameters.AddWithValue("k", key);
                    await cmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch { }
            finally
            {
                await conn.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
