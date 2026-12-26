using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tamma.Activities.BrainCell;

/// <summary>Result of evaluating the next backoff pause for a temporary step error.</summary>
public sealed record RetryPauseDecision(
    bool ShouldRetry,
    long PauseMs,
    int Attempt,
    int MaxAttempts,
    long RemainingWindowMs,
    string? StopReason)
{
    public static RetryPauseDecision Retry(long pauseMs, int attempt, int maxAttempts, long remainingWindowMs)
        => new(true, pauseMs, attempt, maxAttempts, remainingWindowMs, null);

    public static RetryPauseDecision Stop(string stopReason, int maxAttempts, long remainingWindowMs)
        => new(false, 0, 0, maxAttempts, remainingWindowMs, stopReason);
}

/// <summary>
/// Data-driven retry backoff schedule and independent wall-clock time limit for temporary step errors,
/// with code-enforced safety floors.
/// Default pauses: 10 s, 30 s, 1 min, 3 min, 5 min (580 s sum); default wall-clock time limit: 1200 s (20 min),
/// counted from the first failure so step work, pauses, and downtime all fit without starving the final pause.
/// </summary>
public sealed class RetryBackoffSchedule
{
    /// <summary>Default pause durations in seconds: 10 s, 30 s, 1 min, 3 min, 5 min.</summary>
    public static readonly IReadOnlyList<int> DefaultPausesSeconds = new[] { 10, 30, 60, 180, 300 };

    /// <summary>Default wall-clock time limit (seconds) from the first failure.</summary>
    public const int DefaultTimeLimitSeconds = 1200;

    // Safety floors enforced in code: flow data can customize or tighten, never loosen past these bounds.
    public const int MinPauseSeconds = 1;
    public const int MaxPauseSeconds = 3600;
    public const int MaxPauses = 10;
    public const int MaxTotalSeconds = 3600;
    public const int MinTimeLimitSeconds = 1;
    public const int MaxTimeLimitSeconds = 7200;

    public static readonly RetryBackoffSchedule Default = new(DefaultPausesSeconds, DefaultTimeLimitSeconds * 1000L);

    public IReadOnlyList<int> PausesSeconds { get; }

    /// <summary>Sum of configured pause durations in milliseconds.</summary>
    public long TotalPauseMs { get; }

    /// <summary>Independent wall-clock time limit in milliseconds from the first failure (default 1,200,000 ms).</summary>
    public long TimeLimitMs { get; }

    /// <summary>Alias for <see cref="TimeLimitMs"/> (total allowed wall-clock window from first failure).</summary>
    public long TotalWindowMs => TimeLimitMs;

    private RetryBackoffSchedule(IReadOnlyList<int> pausesSeconds, long timeLimitMs)
    {
        PausesSeconds = pausesSeconds;
        long total = 0;
        foreach (var s in pausesSeconds) total += s * 1000L;
        TotalPauseMs = total;
        TimeLimitMs = Math.Max(0, timeLimitMs);
    }

    /// <summary>Validates flow-supplied <c>retry_backoff_seconds</c> and optional <c>retry_time_limit_seconds</c>.</summary>
    public static IReadOnlyList<string> Validate(
        IReadOnlyList<int>? pausesSeconds,
        string fieldName = "retry_backoff_seconds",
        int? timeLimitSeconds = null,
        string timeLimitFieldName = "retry_time_limit_seconds")
    {
        var errors = new List<string>();
        long total = 0;
        if (pausesSeconds is not null)
        {
            if (pausesSeconds.Count > MaxPauses)
                errors.Add($"{fieldName}: at most {MaxPauses} pauses are allowed");

            for (var i = 0; i < pausesSeconds.Count; i++)
            {
                var seconds = pausesSeconds[i];
                if (seconds < MinPauseSeconds || seconds > MaxPauseSeconds)
                    errors.Add($"{fieldName}[{i}]: must be between {MinPauseSeconds} and {MaxPauseSeconds} seconds");
                else
                    total += seconds;
            }

            if (total > MaxTotalSeconds)
                errors.Add($"{fieldName}: total pause time ({total}s) exceeds maximum {MaxTotalSeconds}s");
        }

        if (timeLimitSeconds is { } limit)
        {
            if (limit < MinTimeLimitSeconds || limit > MaxTimeLimitSeconds)
                errors.Add($"{timeLimitFieldName}: must be between {MinTimeLimitSeconds} and {MaxTimeLimitSeconds} seconds");
            else if (pausesSeconds is { Count: > 0 } && limit < total)
                errors.Add($"{timeLimitFieldName}: ({limit}s) must be at least the sum of {fieldName} ({total}s)");
        }

        return errors;
    }

    /// <summary>
    /// Builds a schedule from flow data, clamping to safety floors (defense in depth).
    /// Null <paramref name="pausesSeconds"/> uses <see cref="DefaultPausesSeconds"/>; empty list disables retries.
    /// Null <paramref name="timeLimitSeconds"/> defaults to <see cref="DefaultTimeLimitSeconds"/> (1200s, or total pause sum if larger).
    /// </summary>
    public static RetryBackoffSchedule FromData(IReadOnlyList<int>? pausesSeconds, int? timeLimitSeconds = null)
    {
        IReadOnlyList<int> pauses;
        long totalPauseSeconds = 0;
        if (pausesSeconds is null)
        {
            pauses = DefaultPausesSeconds;
            foreach (var s in pauses) totalPauseSeconds += s;
        }
        else if (pausesSeconds.Count == 0)
        {
            pauses = Array.Empty<int>();
        }
        else
        {
            var clamped = new List<int>(Math.Min(pausesSeconds.Count, MaxPauses));
            for (var i = 0; i < pausesSeconds.Count && clamped.Count < MaxPauses; i++)
            {
                var s = Math.Clamp(pausesSeconds[i], MinPauseSeconds, MaxPauseSeconds);
                if (totalPauseSeconds + s > MaxTotalSeconds) break;
                clamped.Add(s);
                totalPauseSeconds += s;
            }
            pauses = clamped;
        }

        long limitSeconds = timeLimitSeconds is { } explicitLimit
            ? Math.Clamp(explicitLimit, MinTimeLimitSeconds, MaxTimeLimitSeconds)
            : Math.Max(DefaultTimeLimitSeconds, totalPauseSeconds);

        return new RetryBackoffSchedule(pauses, limitSeconds * 1000L);
    }

    private sealed record StoredSchedule(
        [property: JsonPropertyName("pauses")] IReadOnlyList<int> Pauses,
        [property: JsonPropertyName("time_limit_seconds")] int TimeLimitSeconds);

    /// <summary>Serializes pauses and wall-clock time limit as compact JSON for workflow properties.</summary>
    public string ToJson()
        => JsonSerializer.Serialize(new StoredSchedule(PausesSeconds, (int)Math.Clamp(TimeLimitMs / 1000L, MinTimeLimitSeconds, MaxTimeLimitSeconds)));

    /// <summary>Parses either the stored object format or a legacy JSON int array; null or blank returns <see cref="Default"/>.</summary>
    public static RetryBackoffSchedule FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Default;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                var list = JsonSerializer.Deserialize<List<int>>(json);
                return FromData(list);
            }
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var stored = JsonSerializer.Deserialize<StoredSchedule>(json);
                if (stored is not null)
                    return FromData(stored.Pauses, stored.TimeLimitSeconds);
            }
            return Default;
        }
        catch (JsonException)
        {
            return Default;
        }
    }

    /// <summary>
    /// Computes whether to retry after a temporary error using the persisted wall-clock deadline
    /// (<c>firstFailureAtMs + TimeLimitMs</c>) so step work, pauses, and downtime all count against the independent limit.
    /// </summary>
    public RetryPauseDecision NextDecisionWithDeadline(
        int retriesAlreadyDone, long nowMs, long deadlineMs, long? serviceRetryAfterMs = null)
    {
        var done = Math.Max(0, retriesAlreadyDone);
        var max = PausesSeconds.Count;

        if (done >= max)
            return RetryPauseDecision.Stop(StepErrorClassifier.TemporaryErrorExhausted, max, 0);

        var remainingWindowMs = Math.Max(0, deadlineMs - nowMs);
        if (remainingWindowMs <= 0)
            return RetryPauseDecision.Stop(StepErrorClassifier.TemporaryErrorExhausted, max, 0);

        var scheduledMs = PausesSeconds[done] * 1000L;

        if (serviceRetryAfterMs is > 0 and var requestedMs)
        {
            if (requestedMs > remainingWindowMs)
                return RetryPauseDecision.Stop(StepErrorClassifier.RetryAfterExceedsWindow, max, remainingWindowMs);

            var pauseMs = Math.Max(scheduledMs, requestedMs);
            if (pauseMs > remainingWindowMs)
                return RetryPauseDecision.Stop(StepErrorClassifier.RetryAfterExceedsWindow, max, remainingWindowMs);

            return RetryPauseDecision.Retry(pauseMs, done + 1, max, remainingWindowMs);
        }

        if (scheduledMs > remainingWindowMs)
            return RetryPauseDecision.Stop(StepErrorClassifier.TemporaryErrorExhausted, max, remainingWindowMs);

        return RetryPauseDecision.Retry(scheduledMs, done + 1, max, remainingWindowMs);
    }

    /// <summary>Convenience wrapper using <c>elapsedMs</c> against <see cref="TimeLimitMs"/>.</summary>
    public RetryPauseDecision NextDecision(int retriesAlreadyDone, long elapsedMs = 0, long? serviceRetryAfterMs = null)
        => NextDecisionWithDeadline(retriesAlreadyDone, Math.Max(0, elapsedMs), TimeLimitMs, serviceRetryAfterMs);
}
