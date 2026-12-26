using System.Buffers.Binary;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using Elsa.Common.DistributedHosting;
using Medallion.Threading;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Cross-process PostgreSQL session advisory-lock implementation of
/// <see cref="IDistributedLockProvider"/> (zero extra NuGet dependencies — uses Npgsql).
///
/// <para>Uses a dedicated Npgsql connection pool (<c>Application Name=tamma-locks</c>,
/// configurable <c>MaxPoolSize</c> defaulting to <see cref="DefaultMaxLockPoolSize"/>) isolated
/// from EF Core's connection pool so lock holders waiting on EF queries can never starve EF Core
/// connections.</para>
///
/// <para>Coordinates multiple cells sharing one pool Postgres database (e.g.
/// <c>desktop-cell-1</c> + <c>desktop-cell-2</c> against <c>elsa-desktop-db</c>) across:</para>
/// <list type="bullet">
///   <item><see cref="DistributedLockingWorkflowRuntime"/> (every <c>IWorkflowClient</c>
///     execution/resume/cancel, including Elsa's <c>DelayFor</c> timer <c>ResumeWorkflowTask</c>).</item>
///   <item>Elsa <c>WorkflowRuntimeFeature.DistributedLockProvider</c> (<c>WorkflowResumer</c>).</item>
///   <item><see cref="WorkflowSeeder"/> startup seeding serialization.</item>
///   <item><see cref="ElsaBrainCellBridgeService"/> per-instance step/respond serialization.</item>
/// </list>
/// <para>PostgreSQL releases session advisory locks automatically if the underlying TCP
/// connection drops; when a lock handle is disposed normally, <c>pg_advisory_unlock</c> runs
/// before returning the connection to the dedicated lock pool (and Npgsql resets pooled
/// sessions with <c>DISCARD ALL</c> on reuse).</para>
/// </summary>
public sealed class PostgresAdvisoryDistributedLockProvider : IDistributedLockProvider
{
    public const int DefaultMaxLockPoolSize = 50;
    public const int MinLockPoolSize = 4;
    public const int MaxAllowedLockPoolSize = 200;

    private readonly string _lockConnectionString;

    public PostgresAdvisoryDistributedLockProvider(string connectionString, int? maxPoolSize = null)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("Connection string is required.", nameof(connectionString));
        _lockConnectionString = BuildLockConnectionString(connectionString, maxPoolSize);
    }

    /// <summary>
    /// Resolves the dedicated lock pool size from configuration
    /// (<c>Elsa:DistributedLocking:MaxPoolSize</c> or <c>TAMMA_LOCK_MAX_POOL_SIZE</c>),
    /// defaulting to <see cref="DefaultMaxLockPoolSize"/>.
    /// </summary>
    public static int ResolveMaxPoolSize(IConfiguration? configuration)
    {
        var raw = configuration?["Elsa:DistributedLocking:MaxPoolSize"]
            ?? configuration?["TAMMA_LOCK_MAX_POOL_SIZE"]
            ?? Environment.GetEnvironmentVariable("TAMMA_LOCK_MAX_POOL_SIZE");

        if (int.TryParse(raw, out var configured) && configured > 0)
            return Math.Clamp(configured, MinLockPoolSize, MaxAllowedLockPoolSize);

        return DefaultMaxLockPoolSize;
    }

    /// <summary>
    /// Resolves the workflow-instance lock acquisition timeout from configuration
    /// (<c>Elsa:DistributedLocking:LockAcquisitionTimeout</c>), falling back to Elsa's
    /// <see cref="DistributedLockingOptions.LockAcquisitionTimeout"/> (default 10 minutes).
    /// </summary>
    public static TimeSpan ResolveLockAcquisitionTimeout(
        IConfiguration? configuration,
        DistributedLockingOptions? elsaOptions = null)
    {
        var raw = configuration?["Elsa:DistributedLocking:LockAcquisitionTimeout"];
        if (!string.IsNullOrWhiteSpace(raw))
        {
            if (TimeSpan.TryParse(raw, out var parsed) && parsed > TimeSpan.Zero)
                return parsed;
            if (int.TryParse(raw, out var seconds) && seconds > 0)
                return TimeSpan.FromSeconds(seconds);
        }

        if (elsaOptions is not null && elsaOptions.LockAcquisitionTimeout > TimeSpan.Zero)
            return elsaOptions.LockAcquisitionTimeout;

        return WorkflowInstanceLock.DefaultTimeout;
    }

    /// <summary>
    /// Derives a distinct Npgsql connection string so lock sessions use a dedicated pool
    /// separate from EF Core's connection pool.
    /// </summary>
    public static string BuildLockConnectionString(string connectionString, int? maxPoolSize = null)
    {
        var targetPoolSize = maxPoolSize is > 0
            ? Math.Clamp(maxPoolSize.Value, MinLockPoolSize, MaxAllowedLockPoolSize)
            : DefaultMaxLockPoolSize;

        var builder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = true,
            MaxPoolSize = targetPoolSize,
        };
        builder.ApplicationName = string.IsNullOrWhiteSpace(builder.ApplicationName)
            ? "tamma-locks"
            : builder.ApplicationName.EndsWith("-locks", StringComparison.Ordinal)
                ? builder.ApplicationName
                : $"{builder.ApplicationName}-locks";
        return builder.ConnectionString;
    }

    public IDistributedLock CreateLock(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Lock name is required.", nameof(name));
        return new PostgresAdvisoryLock(_lockConnectionString, name);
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

    private sealed class PostgresAdvisoryHandle : IDistributedSynchronizationHandle
    {
        private readonly NpgsqlConnection _connection;
        private readonly long _key;
        private readonly CancellationTokenSource _handleLostCts = new();
        private readonly CancellationTokenSource _watcherCts = new();
        private readonly Task _watcherTask;
        private int _disposed;

        public PostgresAdvisoryHandle(NpgsqlConnection connection, long key)
        {
            _connection = connection;
            _key = key;
            _connection.StateChange += OnConnectionStateChange;
            _watcherTask = WatchConnectionAsync();
        }

        public CancellationToken HandleLostToken => _handleLostCts.Token;

        private async Task WatchConnectionAsync()
        {
            // Keep an async read pending on the otherwise-idle advisory lock connection so
            // PostgreSQL backend termination (pg_terminate_backend / 57P01) or TCP EOF fires
            // HandleLostToken immediately instead of going unnoticed until Dispose.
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
                // Server terminated the backend or the socket broke: the advisory lock is gone.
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

        private void StopWatcherSync()
        {
            try { _watcherCts.Cancel(); } catch (ObjectDisposedException) { }
            try { _watcherTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
        }

        private async Task StopWatcherAsync()
        {
            try { _watcherCts.Cancel(); } catch (ObjectDisposedException) { }
            try { await _watcherTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _connection.StateChange -= OnConnectionStateChange;
            StopWatcherSync();
            try
            {
                if (_connection.State == ConnectionState.Open)
                {
                    using var cmd = new NpgsqlCommand("SELECT pg_advisory_unlock(@k)", _connection);
                    cmd.Parameters.AddWithValue("k", _key);
                    cmd.ExecuteNonQuery();
                }
            }
            catch
            {
                // If the connection broke, Postgres already dropped the session lock.
            }
            finally
            {
                _connection.Dispose();
                _watcherCts.Dispose();
                _handleLostCts.Dispose();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _connection.StateChange -= OnConnectionStateChange;
            await StopWatcherAsync().ConfigureAwait(false);
            try
            {
                if (_connection.State == ConnectionState.Open)
                {
                    await using var cmd = new NpgsqlCommand("SELECT pg_advisory_unlock(@k)", _connection);
                    cmd.Parameters.AddWithValue("k", _key);
                    await cmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch
            {
                // If the connection broke, Postgres already dropped the session lock.
            }
            finally
            {
                await _connection.DisposeAsync().ConfigureAwait(false);
                _watcherCts.Dispose();
                _handleLostCts.Dispose();
            }
        }
    }
}
