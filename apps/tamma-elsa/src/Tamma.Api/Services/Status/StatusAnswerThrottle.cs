using System.Collections.Concurrent;

namespace Tamma.Api.Services.Status;

/// <summary>
/// A light per-user limit on status questions. Each one reads up to 500 events plus the task board
/// and the thread list, so a loop of questions (or a script on the chat hub) must not turn into a
/// stream of tenant-wide reads.
/// </summary>
public interface IStatusAnswerThrottle
{
    /// <summary>True when this user may run another status answer now; false when over the limit.</summary>
    bool TryAcquire(Guid tenantId, Guid userId);
}

/// <summary>
/// Sliding window per (tenant, user), in memory: at most <see cref="MaxPerWindow"/> status answers
/// in any <see cref="Window"/>. Per process, deliberately simple: it is a courtesy limit on read
/// cost, not a security boundary.
/// </summary>
public sealed class StatusAnswerThrottle : IStatusAnswerThrottle
{
    public const int MaxPerWindow = 6;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<(Guid Tenant, Guid User), Queue<DateTimeOffset>> _recent = new();
    private readonly TimeProvider _time;

    public StatusAnswerThrottle(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    public bool TryAcquire(Guid tenantId, Guid userId)
    {
        var now = _time.GetUtcNow();
        var queue = _recent.GetOrAdd((tenantId, userId), _ => new Queue<DateTimeOffset>());
        lock (queue)
        {
            while (queue.Count > 0 && now - queue.Peek() >= Window)
                queue.Dequeue();
            if (queue.Count >= MaxPerWindow)
                return false;
            queue.Enqueue(now);
        }

        // Keep the map from growing with every user ever seen.
        if (_recent.Count > 4096)
        {
            foreach (var (key, q) in _recent)
            {
                lock (q)
                {
                    if (q.Count == 0 || now - q.Peek() >= Window)
                        _recent.TryRemove(key, out _);
                }
            }
        }
        return true;
    }
}
