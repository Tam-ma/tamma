using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NUnit.Framework;
using Tamma.Api.Services.TenantStatus;
using Tamma.Data.Abstractions;
using Tamma.Data.Pooling;

namespace Tamma.Activities.Tests.TenantStatus;

/// <summary>
/// An eviction is in the listener's in-flight tracker before it starts, so StopAsync's drain
/// and the in-flight gauge never miss one that is already running. The eviction used to be
/// started first and tracked after, which is how
/// TenantStatusInvalidationListenerTests.StopAsync_Drains_InFlight_Eviction_Tasks_Within_Bounded_Timeout
/// failed once in CI ("Expected listener.InFlightEvictionCount to be greater than 0 ... but found 0").
/// No database: the notification body is called directly.
/// </summary>
[TestFixture]
public class TenantStatusEvictionTrackingTests
{
    private const int Notifications = 2000;

    [Test]
    public async Task Every_eviction_is_tracked_before_it_starts()
    {
        await using var dataSource = NpgsqlDataSource.Create("Host=unused.invalid");
        var resolver = new TrackerProbeResolver();
        var listener = new TenantStatusInvalidationListener(
            dataSource,
            new MemoryTenantStatusCache(Options.Create(new TenantStatusCacheOptions { TtlSeconds = 60, MaxEntries = 100 })),
            resolver,
            NullLogger<TenantStatusInvalidationListener>.Instance);
        resolver.Listener = listener;

        try
        {
            for (var i = 0; i < Notifications; i++)
            {
                var done = resolver.Next();
                listener.ApplyNotification(PostgresTenantStatusInvalidationBus.ChannelName, Guid.NewGuid().ToString());
                await done.WaitAsync(TimeSpan.FromSeconds(5));
            }

            resolver.Untracked.Should().Be(0,
                $"of {Notifications} evictions, each was in the in-flight tracker when it started");
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (listener.InFlightEvictionCount > 0 && DateTime.UtcNow < deadline)
                await Task.Delay(10);
            listener.InFlightEvictionCount.Should().Be(0, "every finished eviction removes itself from the tracker");
        }
        finally
        {
            listener.Dispose();
        }
    }

    /// <summary>Records, at the start of each eviction, whether the listener was tracking it.</summary>
    private sealed class TrackerProbeResolver : ITenantConnectionResolver
    {
        private TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _untracked;

        public TenantStatusInvalidationListener? Listener { get; set; }
        public int Untracked => Volatile.Read(ref _untracked);

        public Task Next()
        {
            _done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _done.Task;
        }

        public ValueTask EvictAsync(Guid tenantId, CancellationToken cancellationToken = default)
        {
            if (!Listener!.IsTrackingEviction(tenantId)) Interlocked.Increment(ref _untracked);
            _done.TrySetResult();
            return ValueTask.CompletedTask;
        }

        public ValueTask<NpgsqlDataSource> GetDataSourceAsync(Guid tenantId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<NpgsqlDataSource> GetElsaDataSourceAsync(Guid tenantId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<ITenantConnectionLease> LeaseAsync(Guid tenantId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public TenantConnectionPoolStats GetStats() => new(0, 0, 0);
    }
}
