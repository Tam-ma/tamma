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

/// <summary>Event types for a person lifting a provider's refusal hold (tamma-desktop #897).</summary>
public static class ProviderHoldEventTypes
{
    /// <summary>A person's re-run lifted a provider's refusal hold: who, which provider, why.</summary>
    public const string Lifted = "PROVIDER.HOLD.LIFTED";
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
            || (report.Error?.TrimStart().StartsWith(Tamma.Core.Text.ProviderWire.QuotaExhausted, StringComparison.Ordinal) ?? false))
            return ProviderProblems.OutOfUsage;
        if (report.Error?.TrimStart().StartsWith(Tamma.Core.Text.ProviderWire.CredentialUnavailable, StringComparison.Ordinal) ?? false)
            return ProviderProblems.NeedsKey;
        // A 401/403 is the provider refusing the key only when no Tamma gate answered it
        // (TENANT_NOT_ENTITLED is a 403 from Tamma itself, with no provider call), and a 403 only
        // when it says so: one about a model's access, a region or a policy is no refused key.
        if (report.HttpStatus is 401 or 403 && Tamma.Core.Text.ProviderWire.RefusesAccount(report.Error, report.HttpStatus))
            return ProviderProblems.NeedsKey;
        if (!IsProviderWire(report.Error)) return null;
        if (after.State == CircuitBreakerState.Open)
            return ProviderProblems.NotResponding;
        return null;
    }

    /// <summary>
    /// True when the provider refused the account itself (a payment past due, an unusable
    /// subscription, a lost sign-in, or its key: HTTP 401/403): every call fails the same way,
    /// so the provider is taken out of rotation at once for
    /// <see cref="Tamma.Core.Text.AccountRefusal.Hold"/>.
    /// </summary>
    public static bool IsAccountRefusal(ProviderFailureReport report) =>
        Tamma.Core.Text.ProviderWire.RefusesAccount(report.Error, report.HttpStatus);

    /// <summary>
    /// True when the failure came from the provider: its message does not start with one of
    /// Tamma's own codes (entitlement, spend cap, config). The engine reads the same rule
    /// (<see cref="Tamma.Core.Text.ProviderWire"/>), so an error that starts with "ERROR:" is
    /// the provider's in both places.
    /// </summary>
    internal static bool IsProviderWire(string? error) => Tamma.Core.Text.ProviderWire.IsProvidersOwn(error);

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

            var now = _clock.GetUtcNow();
            var fallback = string.IsNullOrWhiteSpace(report.Fallback)
                || string.Equals(report.Fallback.Trim(), provider, StringComparison.OrdinalIgnoreCase)
                ? null
                : report.Fallback.Trim();
            var until = problem switch
            {
                ProviderProblems.NotResponding => after.CircuitOpenUntil,
                ProviderProblems.OutOfUsage => Tamma.Core.Text.ProviderReset.From(report.Error, now),
                _ => null,
            };
            // Other providers that still can't take work: a problem whose time to be back has
            // passed (out of usage until 10:00, at 14:00) no longer counts.
            var others = open.Values
                .Where(p => !string.Equals(p.Provider, provider, StringComparison.OrdinalIgnoreCase) && StillDown(p, now))
                .ToList();
            // A fallback with an open problem of its own can't take the work either (its
            // breaker in this run may still be closed).
            if (fallback is not null && others.Any(p => string.Equals(p.Provider, fallback, StringComparison.OrdinalIgnoreCase)))
                fallback = null;
            // No provider left: when others in the chain can't take work either, the chat lists
            // each one, in the chain's order. A held failure waits for this provider, so it
            // lists none.
            IReadOnlyList<ProviderDown>? down = null;
            if (fallback is null && !report.Held)
            {
                var listed = others
                    .Where(p => report.Chain is null || report.Chain.Contains(p.Provider, StringComparer.OrdinalIgnoreCase))
                    .Select(p => new ProviderDown(p.Provider, p.Problem, p.Until))
                    .OrderBy(d => d.Provider, StringComparer.Ordinal)
                    .ToList();
                if (listed.Count > 0)
                    down = InChainOrder(listed.Prepend(new ProviderDown(provider, problem, until)), report.Chain);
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

    /// <summary>A problem still keeps its provider from work: one with a time to be back keeps it only until then.</summary>
    private static bool StillDown(OpenProblem p, DateTimeOffset now) =>
        !(p.Problem is ProviderProblems.OutOfUsage or ProviderProblems.NotResponding && p.Until is { } u && u <= now);

    /// <summary>The list in the chain's order; with no chain, the failed provider first and the others by name.</summary>
    private static IReadOnlyList<ProviderDown> InChainOrder(IEnumerable<ProviderDown> down, IReadOnlyList<string>? chain)
    {
        var list = down.ToList();
        if (chain is null) return list;
        int At(string provider)
        {
            for (var i = 0; i < chain.Count; i++)
                if (string.Equals(chain[i], provider, StringComparison.OrdinalIgnoreCase)) return i;
            return int.MaxValue;
        }
        return list.Select((d, i) => (d, i)).OrderBy(x => At(x.d.Provider)).ThenBy(x => x.i).Select(x => x.d).ToList();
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
    /// The person asked to carry on (a re-run of a held agent run, the SaaS's Continue;
    /// tamma-desktop #897): every provider held because it refused the account (a payment past
    /// due, an unusable subscription, a lost sign-in or key) is reached again at once, as the
    /// Desktop's Continue lifts the hold. Only a breaker still held for a refusal is lifted
    /// (<see cref="ICircuitBreakerService.LiftHoldAsync"/>); one open for ordinary failures, out
    /// of usage or not responding stays as it is. Its open problem ends without a chat notice
    /// (the person did it), and the lift is recorded (<see cref="ProviderHoldEventTypes.Lifted"/>).
    /// The next refusal holds the provider again. A self-hosted install (no tenant) has no
    /// problem stream: its system-wide breakers held for a refusal are lifted, and each lift is
    /// recorded the same way (with no tenant). Returns the
    /// providers lifted. Never throws.
    /// </summary>
    public async Task<IReadOnlyList<string>> LiftRefusalHoldsAsync(
        Guid? tenantId, ICircuitBreakerService breaker, string? liftedBy = null, CancellationToken ct = default)
    {
        var lifted = new List<string>();
        try
        {
            if (tenantId is not { } tenant || tenant == Guid.Empty)
            {
                foreach (var h in await breaker.ListAsync(null, ct).ConfigureAwait(false))
                    if (h.State == CircuitBreakerState.Open
                        && await breaker.LiftHoldAsync(h.ProviderKey, null, ct).ConfigureAwait(false))
                    {
                        lifted.Add(h.ProviderKey);
                        await TryAppendLiftedAsync(null, h.ProviderKey, null, liftedBy).ConfigureAwait(false);
                    }
                return lifted;
            }

            var open = await OpenProblemsAsync(tenant).ConfigureAwait(false);
            var refused = open.Values.Where(p => RefusalProblems.Contains(p.Problem)).ToList();
            if (refused.Count == 0) return lifted;
            var health = await breaker.ListAsync(tenant, ct).ConfigureAwait(false);
            foreach (var problem in refused)
            {
                if (!health.Any(h => string.Equals(h.ProviderKey, problem.Provider, StringComparison.OrdinalIgnoreCase)
                        && h.State != CircuitBreakerState.Closed))
                    continue;
                if (await LiftAsync(tenant, problem, breaker, liftedBy, ct).ConfigureAwait(false))
                    lifted.Add(problem.Provider);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Refusal holds for tenant {TenantId} could not be lifted", tenantId);
        }
        return lifted;
    }

    /// <summary>
    /// Lift one provider's hold under its gate, so a refusal told meanwhile waits and is told
    /// again after the lift (never lost). Only the very problem that was listed is ended: one
    /// told after the list was read (a new event) is left open, and its breaker held.
    /// </summary>
    private async Task<bool> LiftAsync(
        Guid tenantId, OpenProblem listed, ICircuitBreakerService breaker, string? liftedBy, CancellationToken ct)
    {
        var gate = GateFor(tenantId, listed.Provider);
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        try
        {
            var open = await OpenProblemsAsync(tenantId).ConfigureAwait(false);
            if (!open.TryGetValue(listed.Provider, out var current) || current.Sequence != listed.Sequence) return false;
            if (!await breaker.LiftHoldAsync(listed.Provider, tenantId, ct).ConfigureAwait(false)) return false;
            // The hold is lifted: a lost record of it below never undoes that, nor stops the
            // next provider's lift.
            try
            {
                await AppendAsync(tenantId, ProviderProblemEventTypes.Cleared, listed.Provider, ProviderProblems.Back, null, null).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The problem stays listed until the provider works again (the stale check ends it).
                logger.LogWarning(ex, "The end of provider {Provider}'s problem in tenant {TenantId} was not recorded (lifted by {LiftedBy})",
                    listed.Provider, tenantId, string.IsNullOrWhiteSpace(liftedBy) ? "unknown" : liftedBy);
            }
            await TryAppendLiftedAsync(tenantId, listed.Provider, listed.Problem, liftedBy).ConfigureAwait(false);
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Record a person's lift (an audit row): who, which provider, why. A self-hosted
    /// install (no tenant) is recorded too, with no tenant and no problem.</summary>
    /// <remarks>Never throws: one lost audit row must not stop the other providers' lifts.
    /// A person with no user id is recorded as "unknown".</remarks>
    private async Task TryAppendLiftedAsync(Guid? tenantId, string provider, string? problem, string? liftedBy)
    {
        try
        {
            await AppendLiftedAsync(tenantId, provider, problem, string.IsNullOrWhiteSpace(liftedBy) ? "unknown" : liftedBy).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The lift of provider {Provider}'s hold in tenant {TenantId} was not recorded (lifted by {LiftedBy})",
                provider, tenantId, string.IsNullOrWhiteSpace(liftedBy) ? "unknown" : liftedBy);
        }
    }

    private Task AppendLiftedAsync(Guid? tenantId, string provider, string? problem, string liftedBy) =>
        events.AppendAsync(new DomainEvent
        {
            Type = ProviderHoldEventTypes.Lifted,
            TenantId = tenantId,
            Tags = JsonSerializer.Serialize(new Dictionary<string, string?>
            {
                ["tenantId"] = tenantId?.ToString("D"),
                ["provider"] = provider,
            }),
            Metadata = """{"workflowVersion":"1.0.0","eventSource":"system"}""",
            Data = JsonSerializer.Serialize(new Dictionary<string, string?>
            {
                ["provider"] = provider,
                ["problem"] = problem,
                ["liftedBy"] = liftedBy,
                ["reason"] = "agent_run_rerun",
            }, Json),
        });

    /// <summary>The problems a refused account shows (see <see cref="Classify"/>).</summary>
    private static readonly HashSet<string> RefusalProblems = new(StringComparer.Ordinal)
    {
        ProviderProblems.PaymentDue, ProviderProblems.SubscriptionUnusable, ProviderProblems.NeedsKey,
    };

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
            var ended = new List<string>();
            foreach (var (provider, success) in stale)
                if (await EndProblemAsync(tenantId, provider, tell: true, ct, endedBySuccessAt: success).ConfigureAwait(false))
                    ended.Add(provider);
            var current = ended.Count == stale.Count ? open : await OpenProblemsAsync(tenantId).ConfigureAwait(false);
            return current.Where(kv => !ended.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Provider problems for tenant {TenantId} could not be read", tenantId);
            return new Dictionary<string, OpenProblem>();
        }
    }

    /// <summary>
    /// Providers whose open problem has ended: their breaker is closed and they worked since it
    /// was told. With the success that ended it, so the end is checked again under the
    /// provider's gate (a fresh problem told after that success stays open).
    /// </summary>
    private static IEnumerable<(string Provider, DateTimeOffset Success)> Stale(
        IReadOnlyDictionary<string, OpenProblem> open, IEnumerable<CircuitBreakerStatus> health) =>
        health.Where(h => open.TryGetValue(h.ProviderKey, out var p)
                && h.State == CircuitBreakerState.Closed && h.LastSuccess is { } s && s > p.Since)
            .Select(h => (h.ProviderKey, h.LastSuccess!.Value));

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
                .Where(k => !string.Equals(k.Provider, provider, StringComparison.Ordinal)).ToList();
            foreach (var (other, success) in stale)
                await EndProblemAsync(tenantId, other, tell: true, ct, endedBySuccessAt: success).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Provider problems for tenant {TenantId} could not be checked", tenantId);
        }
    }

    /// <summary>
    /// End the provider's open problem. <paramref name="endedBySuccessAt"/> is the success a
    /// stale-problem check saw: the problem ends only if it was told before that success, read
    /// again under the gate. True when it ended.
    /// </summary>
    private async Task<bool> EndProblemAsync(
        Guid tenantId, string provider, bool tell, CancellationToken ct, DateTimeOffset? endedBySuccessAt = null)
    {
        var gate = GateFor(tenantId, provider);
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        try
        {
            var open = await OpenProblemsAsync(tenantId).ConfigureAwait(false);
            if (!open.TryGetValue(provider, out var current)) return false;
            if (endedBySuccessAt is { } success && current.Since >= success) return false;
            if (tell)
                await publisher.PublishAsync(tenantId, new ProviderProblem(provider, ProviderProblems.Back, null, null), ct).ConfigureAwait(false);
            await AppendAsync(tenantId, ProviderProblemEventTypes.Cleared, provider, ProviderProblems.Back, null, null).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Provider {Provider} being back in tenant {TenantId} was not recorded", provider, tenantId);
            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>An open problem: the latest problem event for its provider is a report.</summary>
    /// <param name="Sequence">The reporting event's place in the stream: two problems told in
    /// the same instant still differ.</param>
    public sealed record OpenProblem(string Provider, string Problem, string? Fallback, DateTimeOffset? Until, DateTimeOffset Since, long Sequence = 0);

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
                    new DateTimeOffset(DateTime.SpecifyKind(e.CreatedAt, DateTimeKind.Utc)), e.SequenceNumber);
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
