using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Medallion.Threading;
using Npgsql;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Cross-process PostgreSQL session advisory-lock implementation of
/// <see cref="IDistributedLockProvider"/> (zero extra NuGet dependencies — uses Npgsql).
///
/// <para>Coordinates multiple cells sharing one pool Postgres database (e.g.
/// <c>desktop-cell-1</c> + <c>desktop-cell-2</c> against <c>elsa-desktop-db</c>) across:</para>
/// <list type="bullet">
///   <item>Elsa <c>WorkflowRuntimeFeature.DistributedLockProvider</c> (workflow instance execution,
///     bookmark resumption, and <c>DelayFor</c> timer firing vs. <c>/respond</c>).</item>
///   <item><see cref="WorkflowSeeder"/> startup seeding serialization.</item>
///   <item><see cref="ElsaBrainCellBridgeService"/> per-instance step/respond serialization.</item>
/// </list>
/// <para>Because PostgreSQL automatically releases session advisory locks when the holding
/// connection closes or crashes, dead processes can never leave orphaned locks behind.</para>
/// </summary>
public sealed class PostgresAdvisoryDistributedLockProvider : IDistributedLockProvider
{
    private readonly string _connectionString;

    public PostgresAdvisoryDistributedLockProvider(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("Connection string is required.", nameof(connectionString));
        _connectionString = connectionString;
    }

    public IDistributedLock CreateLock(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Lock name is required.", nameof(name));
        return new PostgresAdvisoryLock(_connectionString, name);
    }

    public static long ComputeAdvisoryKey(string name)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"tamma:elsa:lock:{name}"));
        return BinaryPrimitives.ReadInt64LittleEndian(hash.AsSpan(0, 8));
    }

    private sealed class PostgresAdvisoryLock(string connectionString, string name) : IDistributedLock
    {
        private readonly long _key = ComputeAdvisoryKey(name);

        public string Name => name;

        public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken cancellationToken = default)
            => TryAcquireAsync(timeout, cancellationToken).AsTask().GetAwaiter().GetResult();

        public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            => AcquireAsync(timeout, cancellationToken).AsTask().GetAwaiter().GetResult();

        public async ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(
            TimeSpan timeout = default,
            CancellationToken cancellationToken = default)
        {
            var conn = new NpgsqlConnection(connectionString);
            try
            {
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                var deadline = timeout == Timeout.InfiniteTimeSpan
                    ? DateTime.MaxValue
                    : DateTime.UtcNow + (timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout);

                while (true)
                {
                    await using (var cmd = new NpgsqlCommand("SELECT pg_try_advisory_lock(@k)", conn))
                    {
                        cmd.Parameters.AddWithValue("k", _key);
                        var acquired = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                        if (acquired is true)
                            return new PostgresAdvisoryHandle(conn, _key);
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
                        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
            catch
            {
                await conn.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        public async ValueTask<IDistributedSynchronizationHandle> AcquireAsync(
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            if (timeout is null || timeout == Timeout.InfiniteTimeSpan)
            {
                var conn = new NpgsqlConnection(connectionString);
                try
                {
                    await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                    await using var cmd = new NpgsqlCommand("SELECT pg_advisory_lock(@k)", conn);
                    cmd.Parameters.AddWithValue("k", _key);
                    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    return new PostgresAdvisoryHandle(conn, _key);
                }
                catch
                {
                    await conn.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }

            var handle = await TryAcquireAsync(timeout.Value, cancellationToken).ConfigureAwait(false);
            return handle ?? throw new TimeoutException(
                $"Timed out after {timeout.Value} waiting for PostgreSQL advisory lock '{name}'.");
        }
    }

    private sealed class PostgresAdvisoryHandle(NpgsqlConnection connection, long key) : IDistributedSynchronizationHandle
    {
        private int _disposed;

        public CancellationToken HandleLostToken => CancellationToken.None;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                if (connection.State == System.Data.ConnectionState.Open)
                {
                    using var cmd = new NpgsqlCommand("SELECT pg_advisory_unlock(@k)", connection);
                    cmd.Parameters.AddWithValue("k", key);
                    cmd.ExecuteNonQuery();
                }
            }
            catch
            {
                // Connection close releases the session advisory lock on the Postgres server.
            }
            finally
            {
                connection.Dispose();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                if (connection.State == System.Data.ConnectionState.Open)
                {
                    await using var cmd = new NpgsqlCommand("SELECT pg_advisory_unlock(@k)", connection);
                    cmd.Parameters.AddWithValue("k", key);
                    await cmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch
            {
                // Connection close releases the session advisory lock on the Postgres server.
            }
            finally
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
