using System.Text.Json;
using Tamma.Api.Services.Channels;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Channels;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Providers;

/// <summary>Event types for provider problems told to people (port of tamma-desktop #630).</summary>
public static class ProviderProblemEventTypes
{
    /// <summary>A provider problem was found and sent to the Orchestrator.</summary>
    public const string Reported = "PROVIDER.PROBLEM.REPORTED";

    /// <summary>A provider with a reported problem worked again.</summary>
    public const string Cleared = "PROVIDER.PROBLEM.CLEARED";

    /// <summary>The prefix both share, for the stream read.</summary>
    public const string Prefix = "PROVIDER.PROBLEM.";
}

/// <summary>
/// What the engine says about a failed provider call (all optional). <see cref="Held"/> is a
/// failure that runs on no other provider (#598): the work waits for this one, so no list of
/// other providers is told. <see cref="Chain"/> is the run's provider chain, so the list of
/// providers that can't take work names only providers the work could use.
/// </summary>
public sealed record ProviderFailureReport(
    string? FailureCode,
    int? HttpStatus,
    string? Error,
    string? Fallback,
    bool Held = false,
    IReadOnlyList<string>? Chain = null);

/// <summary>Sends a <see cref="ProviderProblem"/> to the tenant's Orchestrator.</summary>
public interface IProviderProblemPublisher
{
    Task PublishAsync(Guid tenantId, ProviderProblem problem, CancellationToken ct = default);
}

/// <summary>Publishes through the channel outbox (persisted before any hub send).</summary>
public sealed class OutboxProviderProblemPublisher(ChannelOutboxService outbox) : IProviderProblemPublisher
{
    public Task PublishAsync(Guid tenantId, ProviderProblem problem, CancellationToken ct = default) =>
        outbox.EnqueueAsync(new ChannelEnvelope(
            UuidV7.NewGuid(), tenantId, ChannelAudience.Orchestrator, null, problem, DateTimeOffset.UtcNow), ct);
}

/// <summary>
/// Port of tamma-desktop #630: provider problems are told by the Orchestrator in the main chat,
/// once per problem, and once more when the provider is back. The engine reports every failed
/// and successful provider call to the breaker endpoints; this decides which of them is news.
///
/// <list type="bullet">
///   <item>Out of usage (<c>quota</c>), a refused key (HTTP 401/403, or no usable key) and a
///     billing or sign-in refusal (a payment past due, an unusable subscription) are news at
///     once. Out of usage records when it resets, when the provider's error says so
///     (<see cref="Tamma.Core.Text.ProviderReset"/>).</item>
///   <item>Any other failure is news only when it opens the provider's breaker
///     (not responding).</item>
///   <item>A success is news only when the provider's latest reported problem is still open.</item>
///   <item>When no provider is left (no fallback, or the fallback has an open problem itself)
///     and the failure is not held, the notice lists every provider in the chain that can't
///     take work, and why.</item>
/// </list>
///
/// The open problems are read from the tenant's stream (<c>PROVIDER.PROBLEM.*</c>, the latest
/// <see cref="Scan"/>), so the same problem is told once however many calls hit it, and the
/// dashboard's provider list reads the same answer. A success reads the stream only when the
/// provider failed since its last success.
/// </summary>
public sealed class ProviderProblemReporter(
    IEventRepository events,
    IProviderProblemPublisher publisher,
    ILogger<ProviderProblemReporter> logger,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>How many of the tenant's latest problem events are read.</summary>
    internal const int Scan = 1000;

    /// <summary>The problem a failed call shows, or null when it is not news by itself.</summary>
    public static string? Classify(ProviderFailureReport report, CircuitBreakerStatus after)
    {
        // A billing or sign-in refusal from the provider fails on every call, so it is news at
        // once, and before the limit words (a past-due text links to ".../billing").
        if (IsProviderWire(report.Error))
        {
            switch (Tamma.Core.Text.AccountRefusal.Classify(report.Error))
            {
                case Tamma.Core.Text.AccountRefusalKind.BillingPastDue:
                    return ProviderProblems.PaymentDue;
                case Tamma.Core.Text.AccountRefusalKind.SubscriptionUnusable:
                    return ProviderProblems.SubscriptionUnusable;
                case Tamma.Core.Text.AccountRefusalKind.SignInExpired:
                case Tamma.Core.Text.AccountRefusalKind.NotSignedIn:
                    return ProviderProblems.NeedsKey;
            }
        }
        if (string.Equals(report.FailureCode, "quota", StringComparison.Ordinal)
            || (report.Error?.StartsWith("QUOTA_EXHAUSTED", StringComparison.Ordinal) ?? false))
            return ProviderProblems.OutOfUsage;
        if (report.Error?.StartsWith("PROVIDER_CREDENTIAL_UNAVAILABLE", StringComparison.Ordinal) ?? false)
            return ProviderProblems.NeedsKey;
        // A 401/403 is the provider refusing the key only when no Tamma gate answered it
        // (TENANT_NOT_ENTITLED is a 403 from Tamma itself, with no provider call).
        if (report.HttpStatus is 401 or 403 && IsProviderWire(report.Error))
            return ProviderProblems.NeedsKey;
        if (!IsProviderWire(report.Error)) return null;
        if (after.State == CircuitBreakerState.Open)
            return ProviderProblems.NotResponding;
        return null;
    }

    /// <summary>
    /// True when the provider refused the account itself (a payment past due, an unusable
    /// subscription, a lost sign-in): every call fails the same way, so the provider is taken
    /// out of rotation at once for <see cref="Tamma.Core.Text.AccountRefusal.Hold"/>.
    /// </summary>
    public static bool IsAccountRefusal(ProviderFailureReport report) =>
        IsProviderWire(report.Error)
        && Tamma.Core.Text.AccountRefusal.Classify(report.Error) != Tamma.Core.Text.AccountRefusalKind.None;

    /// <summary>
    /// True when the failure came from the provider: its message carries no code, or the
    /// provider's own (<c>PROVIDER_ERROR</c>, <c>QUOTA_EXHAUSTED</c>,
    /// <c>PROVIDER_CREDENTIAL_UNAVAILABLE</c>). Tamma's own refusals (entitlement, spend cap,
    /// config) are never a provider problem.
    /// </summary>
    internal static bool IsProviderWire(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return true;
        var m = System.Text.RegularExpressions.Regex.Match(error, "^([A-Z][A-Z0-9_]{2,})(:|$)");
        if (!m.Success) return true;
        return m.Groups[1].Value is "PROVIDER_ERROR" or "QUOTA_EXHAUSTED" or "PROVIDER_CREDENTIAL_UNAVAILABLE";
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> Gates = new();

    private static SemaphoreSlim GateFor(Guid tenantId, string provider) =>
        Gates.GetOrAdd($"{tenantId:N}|{provider}", _ => new SemaphoreSlim(1, 1));

    /// <summary>
    /// Tell the Orchestrator about a failed call when it is news. <paramref name="health"/>
    /// reads the tenant's breakers, so another provider's problem that has ended (it worked
    /// since) is ended before it is listed or ruled out as the fallback. Never throws.
    /// </summary>
    public async Task ReportFailureAsync(
        Guid tenantId, string provider, ProviderFailureReport report, CircuitBreakerStatus after,
        CancellationToken ct = default,
        Func<CancellationToken, Task<IReadOnlyList<CircuitBreakerStatus>>>? health = null)
    {
        var problem = Classify(report, after);
        if (problem is null || tenantId == Guid.Empty) return;
        // Before this provider's gate: ending another provider's problem takes that one's gate.
        if (!report.Held && health is not null)
            await EndStaleAsync(tenantId, provider, health, ct).ConfigureAwait(false);
        var gate = GateFor(tenantId, provider);
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            var open = await OpenProblemsAsync(tenantId).ConfigureAwait(false);
            if (open.TryGetValue(provider, out var current) && current.Problem == problem) return;

            var fallback = string.IsNullOrWhiteSpace(report.Fallback)
                || string.Equals(report.Fallback, provider, StringComparison.Ordinal)
                ? null
                : report.Fallback.Trim();
            var until = problem switch
            {
                ProviderProblems.NotResponding => after.CircuitOpenUntil,
                ProviderProblems.OutOfUsage => Tamma.Core.Text.ProviderReset.From(report.Error, _clock.GetUtcNow()),
                _ => null,
            };
            var others = open.Values.Where(p => !string.Equals(p.Provider, provider, StringComparison.Ordinal)).ToList();
            // A fallback with an open problem of its own can't take the work either (its
            // breaker in this run may still be closed).
            if (fallback is not null && others.Any(p => string.Equals(p.Provider, fallback, StringComparison.Ordinal)))
                fallback = null;
            // No provider left: when others in the chain can't take work either, the chat lists
            // each one. A held failure waits for this provider, so it lists none.
            IReadOnlyList<ProviderDown>? down = null;
            if (fallback is null && !report.Held)
            {
                var listed = others
                    .Where(p => report.Chain is null || report.Chain.Contains(p.Provider, StringComparer.OrdinalIgnoreCase))
                    .OrderBy(p => p.Provider, StringComparer.Ordinal)
                    .Select(p => new ProviderDown(p.Provider, p.Problem, p.Until)).ToList();
                if (listed.Count > 0)
                    down = listed.Prepend(new ProviderDown(provider, problem, until)).ToList();
            }
            // Told first, recorded second: a lost record repeats a notice, never loses one.
            await publisher.PublishAsync(tenantId, new ProviderProblem(provider, problem, fallback, until, down), ct).ConfigureAwait(false);
            await AppendAsync(tenantId, ProviderProblemEventTypes.Reported, provider, problem, fallback, until).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Provider problem for {Provider} in tenant {TenantId} was not told", provider, tenantId);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Tell the Orchestrator that a provider is back, when its latest reported problem is open.
    /// <paramref name="failedSinceSuccess"/> is false on a plain success, which reads nothing.
    /// Never throws.
    /// </summary>
    public async Task ReportSuccessAsync(Guid tenantId, string provider, bool failedSinceSuccess, CancellationToken ct = default)
    {
        if (!failedSinceSuccess || tenantId == Guid.Empty) return;
        await EndProblemAsync(tenantId, provider, tell: true, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// An owner reset the provider's breaker: its open problem ends without a chat notice (the
    /// person did it). Never throws.
    /// </summary>
    public Task ReportResetAsync(Guid tenantId, string provider, CancellationToken ct = default) =>
        tenantId == Guid.Empty ? Task.CompletedTask : EndProblemAsync(tenantId, provider, tell: false, ct);

    /// <summary>
    /// The open problems, with any whose provider has worked since it was told ended first (a
    /// success whose report was lost, so the list never shows a stale problem). Never throws:
    /// an unreadable stream lists no problems.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, OpenProblem>> CurrentProblemsAsync(
        Guid tenantId, IEnumerable<CircuitBreakerStatus> health, CancellationToken ct = default)
    {
        try
        {
            var open = await OpenProblemsAsync(tenantId).ConfigureAwait(false);
            var stale = Stale(open, health).ToList();
            if (stale.Count == 0) return open;
            foreach (var provider in stale)
                await EndProblemAsync(tenantId, provider, tell: true, ct).ConfigureAwait(false);
            return open.Where(kv => !stale.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Provider problems for tenant {TenantId} could not be read", tenantId);
            return new Dictionary<string, OpenProblem>();
        }
    }

    /// <summary>Providers whose open problem has ended: their breaker is closed and they worked since it was told.</summary>
    private static IEnumerable<string> Stale(IReadOnlyDictionary<string, OpenProblem> open, IEnumerable<CircuitBreakerStatus> health) =>
        health.Where(h => open.TryGetValue(h.ProviderKey, out var p)
                && h.State == CircuitBreakerState.Closed && h.LastSuccess is { } s && s > p.Since)
            .Select(h => h.ProviderKey);

    /// <summary>End every other provider's stale problem (see <see cref="CurrentProblemsAsync"/>). Never throws.</summary>
    private async Task EndStaleAsync(
        Guid tenantId, string provider, Func<CancellationToken, Task<IReadOnlyList<CircuitBreakerStatus>>> health,
        CancellationToken ct)
    {
        try
        {
            var open = await OpenProblemsAsync(tenantId).ConfigureAwait(false);
            if (!open.Keys.Any(k => !string.Equals(k, provider, StringComparison.Ordinal))) return;
            var stale = Stale(open, await health(ct).ConfigureAwait(false))
                .Where(k => !string.Equals(k, provider, StringComparison.Ordinal)).ToList();
            foreach (var other in stale)
                await EndProblemAsync(tenantId, other, tell: true, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Provider problems for tenant {TenantId} could not be checked", tenantId);
        }
    }

    private async Task EndProblemAsync(Guid tenantId, string provider, bool tell, CancellationToken ct)
    {
        var gate = GateFor(tenantId, provider);
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            var open = await OpenProblemsAsync(tenantId).ConfigureAwait(false);
            if (!open.ContainsKey(provider)) return;
            if (tell)
                await publisher.PublishAsync(tenantId, new ProviderProblem(provider, ProviderProblems.Back, null, null), ct).ConfigureAwait(false);
            await AppendAsync(tenantId, ProviderProblemEventTypes.Cleared, provider, ProviderProblems.Back, null, null).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Provider {Provider} being back in tenant {TenantId} was not recorded", provider, tenantId);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>An open problem: the latest problem event for its provider is a report.</summary>
    public sealed record OpenProblem(string Provider, string Problem, string? Fallback, DateTimeOffset? Until, DateTimeOffset Since);

    /// <summary>The tenant's open provider problems, by provider.</summary>
    public async Task<IReadOnlyDictionary<string, OpenProblem>> OpenProblemsAsync(Guid tenantId)
    {
        var (latest, _) = await events.ListByTenantAsync(tenantId, ProviderProblemEventTypes.Prefix, Scan, 0).ConfigureAwait(false);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var open = new Dictionary<string, OpenProblem>(StringComparer.Ordinal);
        // Most recent first: the first event per provider decides.
        foreach (var e in latest.OrderByDescending(e => e.SequenceNumber))
        {
            var data = Read(e.Data);
            if (data is null || !seen.Add(data.Provider)) continue;
            if (e.Type == ProviderProblemEventTypes.Reported)
            {
                open[data.Provider] = new OpenProblem(
                    data.Provider, data.Problem, data.Fallback, data.Until,
                    new DateTimeOffset(DateTime.SpecifyKind(e.CreatedAt, DateTimeKind.Utc)));
            }
        }
        return open;
    }

    private sealed record ProblemData(string Provider, string Problem, string? Fallback, DateTimeOffset? Until);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static ProblemData? Read(string json)
    {
        try
        {
            var d = JsonSerializer.Deserialize<ProblemData>(json, Json);
            return d is { Provider.Length: > 0, Problem.Length: > 0 } ? d : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private Task AppendAsync(Guid tenantId, string type, string provider, string problem, string? fallback, DateTimeOffset? until) =>
        events.AppendAsync(new DomainEvent
        {
            Type = type,
            TenantId = tenantId,
            Tags = JsonSerializer.Serialize(new Dictionary<string, string?>
            {
                ["tenantId"] = tenantId.ToString("D"),
                ["provider"] = provider,
            }),
            Metadata = """{"workflowVersion":"1.0.0","eventSource":"system"}""",
            Data = JsonSerializer.Serialize(new ProblemData(provider, problem, fallback, until), Json),
        });
}
