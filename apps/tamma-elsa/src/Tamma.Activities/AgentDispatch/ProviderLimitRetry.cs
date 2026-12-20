using Tamma.Activities.AgentDispatch.Models;

namespace Tamma.Activities.AgentDispatch;

/// <summary>What to do after a runner's agent stopped at a provider limit.</summary>
/// <param name="Kind"><see cref="ProviderLimitRetry.Switch"/>, <see cref="ProviderLimitRetry.Wait"/> or <see cref="ProviderLimitRetry.Person"/>.</param>
/// <param name="Provider">The agent provider the next run uses (switch, wait); the stopped one for person.</param>
/// <param name="Delay">How long to wait before the next run (wait only).</param>
/// <param name="Basis"><c>reset_time</c> when the provider said when the limit resets, else <c>backoff</c> (wait only).</param>
/// <param name="Reason">Why, in plain words, for the event and the log.</param>
public sealed record ProviderLimitStep(string Kind, string Provider, TimeSpan Delay, string? Basis, string Reason);

/// <summary>
/// The order after a provider limit (the Orchestrator's call, 2026-12-06): work never stops for a
/// person while another way exists.
/// <list type="number">
///   <item>Another agent provider the runner can run → re-dispatch on it now, from the pushed partial work.</item>
///   <item>None → wait until the limit resets (the provider's reset time, else a backoff) and
///     re-dispatch on the same provider, from the pushed partial work.</item>
///   <item>Only when no wait can help → a person: the model is not available to the key, or the
///     limit has not reset after <see cref="MaxTotalWait"/>. For the model, the task is held
///     for up to <see cref="RerunHold"/>: the person fixes the key or the model, then asks for a
///     re-run, which dispatches the task again from the pushed work.</item>
/// </list>
/// A re-dispatch keeps the branch, so the next run starts from the work the stopped run pushed.
/// </summary>
public static class ProviderLimitRetry
{
    public const string Switch = "switch";
    public const string Wait = "wait";
    public const string Person = "person";

    /// <summary>A person asked to run a held task again (<see cref="ProviderLimitEventTypes.Redispatched"/>'s step).</summary>
    public const string Rerun = "rerun";

    /// <summary>First backoff; each later wait doubles, up to <see cref="MaxWait"/>.</summary>
    public static readonly TimeSpan FirstWait = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(60);

    /// <summary>
    /// Total waiting before a person is asked (my call, not the owner's): a week covers the
    /// longest usage window a provider resets on; a limit still in place after that is not a limit.
    /// </summary>
    public static readonly TimeSpan MaxTotalWait = TimeSpan.FromDays(7);

    /// <summary>
    /// How long a task stopped by <c>model_unavailable</c> waits for a person's re-run before
    /// it ends as failed (my call, not the owner's: the same week as <see cref="MaxTotalWait"/>).
    /// </summary>
    public static readonly TimeSpan RerunHold = MaxTotalWait;

    /// <summary>
    /// The next step, or null when <paramref name="failureKind"/> is not a provider limit (the
    /// caller's usual failure path). Pure.
    /// </summary>
    /// <param name="otherProviders">Agent providers the runner can run other than <paramref name="provider"/>, best first.</param>
    /// <param name="waits">Waits already done for this task.</param>
    /// <param name="waited">Time already spent waiting for this task.</param>
    /// <param name="resetAt">When the provider said the limit resets, if it did.</param>
    public static ProviderLimitStep? Decide(
        string? failureKind, string provider, IReadOnlyList<string> otherProviders,
        int waits, TimeSpan waited, DateTimeOffset? resetAt, DateTimeOffset now)
    {
        if (!AgentFailureKinds.IsProviderLimit(failureKind)) return null;

        if (otherProviders.Count > 0)
            return new(Switch, otherProviders[0], TimeSpan.Zero, null,
                $"{provider} stopped at {failureKind}; {otherProviders[0]} takes over from the pushed work.");

        if (failureKind == AgentFailureKinds.ModelUnavailable)
            return new(Person, provider, TimeSpan.Zero, null,
                $"The model is not available to the {provider} key and no other provider is set up; waiting will not change that. "
                + "Fix the key or the model, then ask for a re-run.");

        if (waited >= MaxTotalWait)
            return new(Person, provider, TimeSpan.Zero, null,
                $"The {provider} limit has not reset after {MaxTotalWait.TotalDays:0} days of waiting.");

        var (delay, basis) = resetAt is { } at && at > now
            ? (at - now + TimeSpan.FromSeconds(30), "reset_time")
            : (Backoff(waits), "backoff");
        if (waited + delay > MaxTotalWait) delay = MaxTotalWait - waited;
        return new(Wait, provider, delay, basis,
            $"{provider} stopped at {failureKind}; no other provider is set up, so the same provider runs again after the wait.");
    }

    /// <summary>
    /// When the run's error says the provider's limit resets, if it does and that is after
    /// <paramref name="now"/> (<see cref="Tamma.Core.Text.ProviderReset"/>).
    /// </summary>
    public static DateTimeOffset? ResetAt(string? error, DateTimeOffset now) =>
        Tamma.Core.Text.ProviderReset.From(error, now);

    /// <summary><see cref="FirstWait"/> doubled per earlier wait, capped at <see cref="MaxWait"/>.</summary>
    public static TimeSpan Backoff(int waits)
    {
        var minutes = FirstWait.TotalMinutes * Math.Pow(2, Math.Clamp(waits, 0, 16));
        return TimeSpan.FromMinutes(Math.Min(minutes, MaxWait.TotalMinutes));
    }
}

/// <summary>
/// The agent providers the GitHub Actions runner can run (the runner workflow's provider case).
/// One today; adding an agent script to the runner adds it here, and a provider limit then
/// switches to it before waiting.
/// </summary>
public static class RunnerAgentProviders
{
    public static readonly IReadOnlyList<string> Supported = new[] { "claude-code" };

    /// <summary>The providers not in <paramref name="tried"/>, in <see cref="Supported"/> order.</summary>
    public static IReadOnlyList<string> Untried(IEnumerable<string> tried)
        => Untried(Supported, tried);

    /// <summary>The providers of <paramref name="supported"/> not in <paramref name="tried"/>, in order.</summary>
    public static IReadOnlyList<string> Untried(IReadOnlyList<string> supported, IEnumerable<string> tried)
    {
        var used = tried.ToHashSet(StringComparer.Ordinal);
        return supported.Where(p => !used.Contains(p)).ToArray();
    }
}

/// <summary>
/// The steps after a provider limit, one row each, on the waiting task's stream (same tags as
/// <see cref="AgentRunWaitEventTypes"/>). <c>data</c> carries <c>failureKind</c>, <c>step</c>,
/// <c>agentProvider</c>, <c>nextProvider</c>, <c>waits</c>, <c>waitedSeconds</c> and, for a wait,
/// <c>delaySeconds</c>, <c>basis</c> and <c>resumeAt</c>.
/// </summary>
public static class ProviderLimitEventTypes
{
    /// <summary>No other provider can take over: the task waits before the same provider runs again.</summary>
    public const string Waiting = "AGENT_RUN.PROVIDER_LIMIT.WAITING";

    /// <summary>The task was dispatched again from the pushed work: on another provider (switch), after the wait (wait), or on a person's request (rerun, with <c>requestedBy</c>).</summary>
    public const string Redispatched = "AGENT_RUN.PROVIDER_LIMIT.REDISPATCHED";

    /// <summary>
    /// No switch or wait can get past the limit; a person decides (<c>error</c> says why). For
    /// <c>model_unavailable</c>, <c>data.heldForRerun</c> is true and the task waits for a re-run
    /// until <c>data.holdUntil</c> (<c>data.rerunBookmark</c> names the wait).
    /// </summary>
    public const string Escalated = "AGENT_RUN.PROVIDER_LIMIT.ESCALATED";

    /// <summary>A person answered a held task without running it again: <c>data.answer</c> is
    /// <c>stop</c> (the task ends as failed), with <c>data.requestedBy</c> (a user id, never an
    /// email).</summary>
    public const string Answered = "AGENT_RUN.PROVIDER_LIMIT.ANSWERED";

    public static readonly IReadOnlyList<string> All = new[] { Waiting, Redispatched, Escalated, Answered };

    public static string StatusFor(string type) => type switch
    {
        Waiting => "started",
        Escalated => "error",
        _ => "success",
    };
}
