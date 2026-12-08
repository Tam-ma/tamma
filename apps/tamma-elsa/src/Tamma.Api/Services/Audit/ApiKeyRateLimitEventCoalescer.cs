using System.Collections.Concurrent;

namespace Tamma.Api.Services.Audit;

/// <summary>
/// Issue #439 — coalesces <c>AUTH.APIKEY.RATE_LIMITED</c> events so an abusive
/// caller hammering an over-limit key does not turn every refused request into
/// a database write. Every refusal is counted; at most one event per key per
/// <see cref="ApiKeyRateLimitEventCoalescer.Window"/> is written, carrying the
/// number of refusals counted since the previous event for that key.
/// </summary>
public interface IApiKeyRateLimitEventCoalescer
{
    /// <summary>Counts one refusal for <paramref name="apiKeyId"/>. Returns the
    /// number of refusals to report when an event should be written now, or
    /// <c>null</c> when this refusal is held for the next event. Thread-safe.</summary>
    int? RecordRefusal(Guid apiKeyId);
}

/// <summary>In-process coalescer, one entry per distinct key.</summary>
public sealed class ApiKeyRateLimitEventCoalescer : IApiKeyRateLimitEventCoalescer
{
    /// <summary>At most one event per key per window.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();

    public ApiKeyRateLimitEventCoalescer(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    /// <inheritdoc />
    public int? RecordRefusal(Guid apiKeyId)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var entry = _entries.GetOrAdd(apiKeyId, _ => new Entry());
        lock (entry)
        {
            entry.Pending++;
            if (entry.LastEmittedAt is DateTime last && now - last < Window)
                return null;
            var count = entry.Pending;
            entry.Pending = 0;
            entry.LastEmittedAt = now;
            return count;
        }
    }

    private sealed class Entry
    {
        public int Pending;
        public DateTime? LastEmittedAt;
    }
}
