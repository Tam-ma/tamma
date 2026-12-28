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
/// <summary>
/// Exposes a shared FIFO lock-pool admission gate for operations that hold multiple advisory locks
/// (tree cancel / retention) and background sweep workers, reserving connections for live requests.
/// </summary>
internal interface ILockPoolAdmissionProvider
{
    LockPoolAdmission LockAdmission { get; }
}

/// <summary>
/// FIFO slot-based admission gate guarding a cell's advisory-lock pool budget so concurrent wide
/// tree operations and background sweep workers never exhaust the pool or starve live requests.
/// </summary>
public sealed class LockPoolAdmission
{
    private sealed class Waiter(int slots)
    {
        public int Slots { get; } = slots;
        public TaskCompletionSource<bool> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Cancelled;
    }

    private readonly object _gate = new();
    private readonly Queue<Waiter> _queue = new();
    private readonly int _capacity;
    private readonly AsyncLocal<int> _heldByFlow = new();
    private int _used;

    public LockPoolAdmission(int capacity)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity), "Admission capacity must be at least 1.");
        _capacity = capacity;
    }

    public int Capacity => _capacity;

    public int Used
    {
        get { lock (_gate) return _used; }
    }

    public int HeldByCurrentFlow => _heldByFlow.Value;

    public static LockPoolAdmission? For(IDistributedLockProvider? provider)
        => provider is ILockPoolAdmissionProvider p ? p.LockAdmission : null;

    /// <summary>
    /// Runs <paramref name="body"/> while holding at least <paramref name="slots"/> admission slots
    /// (clamped to <see cref="Capacity"/>). Nested calls on the same async execution flow reuse the
    /// slots already held by the outer frame without re-queuing.
    /// </summary>
    public async Task<T> RunWithSlotsAsync<T>(
        int slots, TimeSpan timeout, CancellationToken ct, Func<Task<T>> body)
    {
        if (slots < 1) throw new ArgumentOutOfRangeException(nameof(slots));
        var requested = Math.Min(slots, _capacity);
        var alreadyHeld = _heldByFlow.Value;
        if (alreadyHeld >= requested)
            return await body().ConfigureAwait(false);

        var needed = requested - alreadyHeld;
        await AcquireSlotsAsync(needed, timeout, ct).ConfigureAwait(false);
        _heldByFlow.Value = alreadyHeld + needed;
        try
        {
            return await body().ConfigureAwait(false);
        }
        finally
        {
            _heldByFlow.Value = alreadyHeld;
            Release(needed);
        }
    }

    private async Task AcquireSlotsAsync(int needed, TimeSpan timeout, CancellationToken ct)
    {
        Waiter? waiter = null;
        lock (_gate)
        {
            if (_queue.Count == 0 && _used + needed <= _capacity)
            {
                _used += needed;
                return;
            }
            waiter = new Waiter(needed);
            _queue.Enqueue(waiter);
        }

        using var timeoutCts = timeout == Timeout.InfiniteTimeSpan
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeoutCts is not null)
            timeoutCts.CancelAfter(timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout);
        var waitCt = timeoutCts?.Token ?? ct;

        using var reg = waitCt.Register(() =>
        {
            lock (_gate)
            {
                if (!waiter.Tcs.Task.IsCompleted)
                {
                    waiter.Cancelled = true;
                    waiter.Tcs.TrySetResult(false);
                    DrainLocked();
                }
            }
        });

        var granted = await waiter.Tcs.Task.ConfigureAwait(false);
        if (!granted)
        {
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"Timed out after {timeout} waiting for {needed} lock pool admission slot(s).");
        }
    }

    private void Release(int slots)
    {
        lock (_gate)
        {
            _used -= slots;
            if (_used < 0) _used = 0;
            DrainLocked();
        }
    }

    private void DrainLocked()
    {
        while (_queue.Count > 0)
        {
            var head = _queue.Peek();
            if (head.Cancelled)
            {
                _queue.Dequeue();
                continue;
            }
            if (_used + head.Slots > _capacity)
                break;
            _queue.Dequeue();
            _used += head.Slots;
            if (!head.Tcs.TrySetResult(true))
                _used -= head.Slots;
        }
    }
}

public sealed class PostgresAdvisoryDistributedLockProvider : IDistributedLockProvider, ILockPoolAdmissionProvider
{
    private const int MaxParallelFanOut =
        DesktopCyclePolicy.MaxFanOutWidth > CatalogForEach.MaxFlows
            ? DesktopCyclePolicy.MaxFanOutWidth
            : CatalogForEach.MaxFlows;

    /// <summary>
    /// Maximum simultaneous per-instance locks one tree operation can hold:
    /// 1 root + widest single fan-out (8) across remaining nesting depth (MaxDepth - 1 = 2) = 17.
    /// Nested <c>for_each</c> stages are rejected by <see cref="BrainFlows.BrainFlowSubflows"/>.
    /// </summary>
    public const int MaxTreeLocks = 1 + MaxParallelFanOut * (BrainFlows.BrainFlowSubflows.MaxDepth - 1);

    private const int LockPoolReserve = 7;

    public const int DefaultMaxLockPoolSize = 50;
    public const int MinLockPoolSize = MaxTreeLocks + LockPoolReserve;
    public const int MaxAllowedLockPoolSize = 200;

    private readonly string _lockConnectionString;
    private readonly int _maxPoolSize;
    private readonly bool _includeKeyComment;
    private readonly LockPoolAdmission _lockAdmission;

    public PostgresAdvisoryDistributedLockProvider(string connectionString, int? maxPoolSize = null, bool includeKeyComment = false)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("Connection string is required.", nameof(connectionString));
        _maxPoolSize = maxPoolSize is > 0
            ? Math.Clamp(maxPoolSize.Value, MinLockPoolSize, MaxAllowedLockPoolSize)
            : DefaultMaxLockPoolSize;
        _lockConnectionString = BuildLockConnectionString(connectionString, _maxPoolSize);
        _includeKeyComment = includeKeyComment;
        _lockAdmission = new LockPoolAdmission(Math.Max(MaxTreeLocks, _maxPoolSize - LockPoolReserve));
    }

    /// <summary>Shared FIFO admission gate reserving <see cref="LockPoolReserve"/> connections for live single-instance requests.</summary>
    public LockPoolAdmission LockAdmission => _lockAdmission;

    /// <summary>
    /// Opt-in setting (<c>Elsa:DistributedLocking:IncludeKeyComment</c> or
    /// <c>TAMMA_LOCK_QUERY_COMMENTS=true</c>, default <c>false</c>) that appends the numeric hash
    /// key comment to <c>pg_try_advisory_lock</c> queries for lock-overlap test harnesses.
    /// </summary>
    public static bool ResolveIncludeKeyComment(IConfiguration? configuration)
    {
        var raw = configuration?["Elsa:DistributedLocking:IncludeKeyComment"]
            ?? configuration?["TAMMA_LOCK_QUERY_COMMENTS"]
            ?? Environment.GetEnvironmentVariable("TAMMA_LOCK_QUERY_COMMENTS");
        return string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(raw, "1", StringComparison.Ordinal);
    }

    /// <summary>Configured maximum number of connections in the dedicated advisory-lock pool.</summary>
    public int MaxPoolSize => _maxPoolSize;

    /// <summary>
    /// Resolves the dedicated lock pool size from configuration
    /// (<c>Elsa:DistributedLocking:MaxPoolSize</c> or <c>TAMMA_LOCK_MAX_POOL_SIZE</c>),
    /// defaulting to <see cref="DefaultMaxLockPoolSize"/> and raising smaller values to
    /// <see cref="MinLockPoolSize"/> so a full workflow tree operation always fits.
    /// </summary>
    public static int ResolveMaxPoolSize(IConfiguration? configuration, Action<string>? onClamped = null)
    {
        var raw = configuration?["Elsa:DistributedLocking:MaxPoolSize"]
            ?? configuration?["TAMMA_LOCK_MAX_POOL_SIZE"]
            ?? Environment.GetEnvironmentVariable("TAMMA_LOCK_MAX_POOL_SIZE");

        if (int.TryParse(raw, out var configured) && configured > 0)
        {
            if (configured < MinLockPoolSize)
            {
                onClamped?.Invoke(
                    $"Configured lock pool size {configured} is below the minimum {MinLockPoolSize} needed for a full workflow tree; using {MinLockPoolSize}.");
                return MinLockPoolSize;
            }
            return Math.Min(configured, MaxAllowedLockPoolSize);
        }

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
    /// separate from EF Core's connection pool. Two cells sharing one database can open up to
    /// twice this pool, in addition to their normal database connections.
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
        return new PostgresAdvisoryLock(_lockConnectionString, name, _includeKeyComment);
    }

    public static long ComputeAdvisoryKey(string name)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"tamma:elsa:lock:{name}"));
        return BinaryPrimitives.ReadInt64LittleEndian(hash.AsSpan(0, 8));
    }

    private sealed class PostgresAdvisoryLock(string connectionString, string name, bool includeKeyComment) : IDistributedLock
    {
        private readonly long _key = ComputeAdvisoryKey(name);
        private readonly string _tryAcquireSql = includeKeyComment
            ? $"SELECT pg_try_advisory_lock(@k) /* key:{ComputeAdvisoryKey(name).ToString(System.Globalization.CultureInfo.InvariantCulture)} */"
            : "SELECT pg_try_advisory_lock(@k)";

        public string Name => name;

        public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken cancellationToken = default)
            => TryAcquireAsync(timeout, cancellationToken).AsTask().GetAwaiter().GetResult();

        public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            => AcquireAsync(timeout, cancellationToken).AsTask().GetAwaiter().GetResult();

        public async ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(
            TimeSpan timeout = default,
            CancellationToken cancellationToken = default)
        {
            var effectiveTimeout = timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan
                ? TimeSpan.Zero
                : timeout;
            // A zero timeout still makes one real nonblocking attempt (pg_try_advisory_lock)
            // rather than pre-canceling before opening the connection.
            var singleTry = effectiveTimeout == TimeSpan.Zero;
            using var timeoutCts = effectiveTimeout == Timeout.InfiniteTimeSpan || singleTry
                ? null
                : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (timeoutCts is not null)
                timeoutCts.CancelAfter(effectiveTimeout);
            var waitCt = timeoutCts?.Token ?? cancellationToken;
            var deadline = effectiveTimeout == Timeout.InfiniteTimeSpan
                ? DateTime.MaxValue
                : DateTime.UtcNow + effectiveTimeout;

            try
            {
                while (true)
                {
                    var conn = new NpgsqlConnection(connectionString);
                    var transferred = false;
                    try
                    {
                        await conn.OpenAsync(waitCt).ConfigureAwait(false);
                        await using var cmd = new NpgsqlCommand(_tryAcquireSql, conn);
                        cmd.Parameters.AddWithValue("k", _key);
                        var acquired = await cmd.ExecuteScalarAsync(waitCt).ConfigureAwait(false);
                        if (acquired is true)
                        {
                            transferred = true;
                            return new PostgresAdvisoryHandle(conn, _key, connectionString);
                        }
                    }
                    finally
                    {
                        // Return the pooled connection BEFORE sleeping so waiting callers never starve the lock pool.
                        if (!transferred)
                            await conn.DisposeAsync().ConfigureAwait(false);
                    }

                    if (singleTry || DateTime.UtcNow >= deadline)
                        return null;

                    var remaining = deadline - DateTime.UtcNow;
                    var delay = remaining < TimeSpan.FromMilliseconds(50)
                        ? remaining
                        : TimeSpan.FromMilliseconds(50);
                    if (delay > TimeSpan.Zero)
                        await Task.Delay(delay, waitCt).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts is { IsCancellationRequested: true })
            {
                return null;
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
                    return new PostgresAdvisoryHandle(conn, _key, connectionString);
                }
                catch
                {
                    await conn.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }

            var handle = await TryAcquireAsync(timeout.Value, cancellationToken).ConfigureAwait(false);
            return handle ?? throw new TimeoutException(
                $"Timed out after {timeout.Value} waiting for PostgreSQL advisory lock.");
        }
    }

    private sealed class PostgresAdvisoryHandle : IDistributedSynchronizationHandle
    {
        private readonly NpgsqlConnection _connection;
        private readonly long _key;
        private readonly string _connectionString;
        private readonly int _backendPid;
        private readonly CancellationTokenSource _handleLostCts = new();
        private readonly CancellationTokenSource _watcherCts = new();
        private readonly Task _watcherTask;
        private int _disposed;

        public PostgresAdvisoryHandle(NpgsqlConnection connection, long key, string connectionString)
        {
            _connection = connection;
            _key = key;
            _connectionString = connectionString;
            _backendPid = connection.ProcessID;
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

        private bool StopWatcherSync()
        {
            try { _watcherCts.Cancel(); } catch (ObjectDisposedException) { }
            try { return _watcherTask.Wait(TimeSpan.FromSeconds(2)); } catch { return true; }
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

        /// <summary>
        /// When the watcher did not stop cleanly within 2 s or <c>pg_advisory_unlock</c> failed,
        /// terminate this backend session so the physical connection is closed instead of reused
        /// in the pool (with a potentially busy socket or held session lock).
        /// </summary>
        private void TerminateStaleBackendSync()
        {
            if (_backendPid <= 0) return;
            try
            {
                using var killConn = new NpgsqlConnection(_connectionString);
                killConn.Open();
                using var cmd = new NpgsqlCommand("SELECT pg_terminate_backend(@pid)", killConn) { CommandTimeout = 2 };
                cmd.Parameters.AddWithValue("pid", _backendPid);
                cmd.ExecuteNonQuery();
            }
            catch
            {
                // Best-effort: backend may already be gone.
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

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _connection.StateChange -= OnConnectionStateChange;
            var watcherStopped = StopWatcherSync();
            var unlocked = false;
            try
            {
                if (watcherStopped && _connection.State == ConnectionState.Open)
                {
                    using var cmd = new NpgsqlCommand("SELECT pg_advisory_unlock(@k)", _connection);
                    cmd.Parameters.AddWithValue("k", _key);
                    cmd.ExecuteNonQuery();
                    unlocked = true;
                }
            }
            catch
            {
                // If the connection broke or was busy, force-close the backend below.
            }
            finally
            {
                if (!unlocked)
                    TerminateStaleBackendSync();
                try { _connection.Close(); } catch { }
                _connection.Dispose();
                _watcherCts.Dispose();
                _handleLostCts.Dispose();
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
                    await using var cmd = new NpgsqlCommand("SELECT pg_advisory_unlock(@k)", _connection);
                    cmd.Parameters.AddWithValue("k", _key);
                    await cmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                    unlocked = true;
                }
            }
            catch
            {
                // If the connection broke or was busy, force-close the backend below.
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
