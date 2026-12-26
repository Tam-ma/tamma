using System.Text.Json;

namespace Tamma.Activities.BrainCell;

/// <summary>Result of evaluating the next backoff pause for a temporary step error.</summary>
/// <param name="ShouldRetry">True when the step should pause for <paramref name="PauseMs"/> and retry; false when retrying stops and counts as a lasting error.</param>
/// <param name="PauseMs">Duration in milliseconds for the durable timer (0 when <paramref name="ShouldRetry"/> is false).</param>
/// <param name="Attempt">1-based retry pause number (1..MaxAttempts) when retrying; 0 when stopping.</param>
/// <param name="MaxAttempts">Total pauses in the schedule.</param>
/// <param name="RemainingWindowMs">Time remaining in the schedule window before this pause.</param>
/// <param name="StopReason">Null when retrying; <see cref="StepErrorClassifier.TemporaryErrorExhausted"/> or <see cref="StepErrorClassifier.RetryAfterExceedsWindow"/> when stopping.</param>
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
/// Data-driven retry backoff schedule for temporary step errors, with code-enforced safety floors.
/// Default pauses: 10 s, 30 s, 1 min, 3 min, 5 min (580 s total).
/// Pure and self-contained so it carries directly into the real-activity flow rebuild.
/// </summary>
public sealed class RetryBackoffSchedule
{
    /// <summary>Default pause durations in seconds: 10 s, 30 s, 1 min, 3 min, 5 min.</summary>
    public static readonly IReadOnlyList<int> DefaultPausesSeconds = new[] { 10, 30, 60, 180, 300 };

    // Safety floors enforced in code: flow data can customize or tighten, never loosen past these bounds.
    public const int MinPauseSeconds = 1;
    public const int MaxPauseSeconds = 3600;
    public const int MaxPauses = 10;
    public const int MaxTotalSeconds = 3600;

    public static readonly RetryBackoffSchedule Default = new(DefaultPausesSeconds);

    public IReadOnlyList<int> PausesSeconds { get; }
    public long TotalWindowMs { get; }

    private RetryBackoffSchedule(IReadOnlyList<int> pausesSeconds)
    {
        PausesSeconds = pausesSeconds;
        long total = 0;
        foreach (var s in pausesSeconds) total += s * 1000L;
        TotalWindowMs = total;
    }

    /// <summary>Validates a flow-supplied list of pause durations (in seconds). Null means default; empty means no automatic retries.</summary>
    public static IReadOnlyList<string> Validate(IReadOnlyList<int>? pausesSeconds, string fieldName = "retry_backoff_seconds")
    {
        var errors = new List<string>();
        if (pausesSeconds is null) return errors;
        if (pausesSeconds.Count > MaxPauses)
            errors.Add($"{fieldName}: at most {MaxPauses} pauses are allowed");

        long total = 0;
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

        return errors;
    }

    /// <summary>
    /// Builds a schedule from flow data, clamping to safety floors (defense in depth).
    /// Null returns <see cref="Default"/>; an empty list disables automatic backoff retries.
    /// </summary>
    public static RetryBackoffSchedule FromData(IReadOnlyList<int>? pausesSeconds)
    {
        if (pausesSeconds is null) return Default;
        if (pausesSeconds.Count == 0) return new RetryBackoffSchedule(Array.Empty<int>());

        var clamped = new List<int>(Math.Min(pausesSeconds.Count, MaxPauses));
        long total = 0;
        for (var i = 0; i < pausesSeconds.Count && clamped.Count < MaxPauses; i++)
        {
            var s = Math.Clamp(pausesSeconds[i], MinPauseSeconds, MaxPauseSeconds);
            if (total + s > MaxTotalSeconds) break;
            clamped.Add(s);
            total += s;
        }
        return new RetryBackoffSchedule(clamped);
    }

    /// <summary>Serializes the pause list as compact JSON for workflow properties.</summary>
    public string ToJson() => JsonSerializer.Serialize(PausesSeconds);

    /// <summary>Parses a JSON array of pause durations; null or blank returns <see cref="Default"/>.</summary>
    public static RetryBackoffSchedule FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Default;
        try
        {
            var list = JsonSerializer.Deserialize<List<int>>(json);
            return FromData(list);
        }
        catch (JsonException)
        {
            return Default;
        }
    }

    /// <summary>
    /// Computes whether to retry after a temporary error using a persisted wall-clock deadline so step work,
    /// backoff pauses, and cell downtime all count toward the schedule's remaining time.
    /// </summary>
    /// <param name="retriesAlreadyDone">Number of backoff pauses already completed for this step.</param>
    /// <param name="nowMs">Current UTC time in Unix milliseconds.</param>
    /// <param name="deadlineMs">Persisted wall-clock deadline (<c>firstErrorAtMs + TotalWindowMs</c>).</param>
    /// <param name="serviceRetryAfterMs">Optional wait requested by the upstream service (<c>Retry-After</c>).</param>
    public RetryPauseDecision NextDecisionWithDeadline(
        int retriesAlreadyDone, long nowMs, long deadlineMs, long? serviceRetryAfterMs = null)
    {
        var done = Math.Max(0, retriesAlreadyDone);
        var max = PausesSeconds.Count;

        if (done >= max)
            return RetryPauseDecision.Stop(StepErrorClassifier.TemporaryErrorExhausted, max, 0);

        long remainingFromSchedule = 0;
        for (var i = done; i < max; i++) remainingFromSchedule += PausesSeconds[i] * 1000L;
        var remainingFromDeadline = Math.Max(0, deadlineMs - nowMs);
        var remainingWindowMs = Math.Min(remainingFromSchedule, remainingFromDeadline);

        var scheduledMs = PausesSeconds[done] * 1000L;

        if (serviceRetryAfterMs is > 0 and var requestedMs)
        {
            // Owner rule: if the service says to wait longer than the time that is left, stop retrying at once.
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

    /// <summary>
    /// Computes whether to retry after a temporary error and for how long given elapsed wall-clock time.
    /// </summary>
    public RetryPauseDecision NextDecision(int retriesAlreadyDone, long elapsedMs = 0, long? serviceRetryAfterMs = null)
        => NextDecisionWithDeadline(retriesAlreadyDone, Math.Max(0, elapsedMs), TotalWindowMs, serviceRetryAfterMs);
}
