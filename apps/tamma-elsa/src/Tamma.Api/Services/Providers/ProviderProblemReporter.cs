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

/// <summary>What the engine says about a failed provider call (all optional).</summary>
public sealed record ProviderFailureReport(
    string? FailureCode,
    int? HttpStatus,
    string? Error,
    string? Fallback);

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
///   <item>Out of usage (<c>quota</c>) and a refused key (HTTP 401/403, or no usable key) are
///     news at once.</item>
///   <item>Any other failure is news only when it opens the provider's breaker
///     (not responding).</item>
///   <item>A success is news only when the provider's latest reported problem is still open.</item>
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
    ILogger<ProviderProblemReporter> logger)
{
    /// <summary>How many of the tenant's latest problem events are read.</summary>
    internal const int Scan = 200;

    /// <summary>The problem a failed call shows, or null when it is not news by itself.</summary>
    public static string? Classify(ProviderFailureReport report, CircuitBreakerStatus after)
    {
        if (string.Equals(report.FailureCode, "quota", StringComparison.Ordinal)
            || (report.Error?.StartsWith("QUOTA_EXHAUSTED", StringComparison.Ordinal) ?? false))
            return ProviderProblems.OutOfUsage;
        if (report.HttpStatus is 401 or 403
            || (report.Error?.StartsWith("PROVIDER_CREDENTIAL_UNAVAILABLE", StringComparison.Ordinal) ?? false))
            return ProviderProblems.NeedsKey;
        if (after.State == CircuitBreakerState.Open)
            return ProviderProblems.NotResponding;
        return null;
    }

    /// <summary>Tell the Orchestrator about a failed call when it is news. Never throws.</summary>
    public async Task ReportFailureAsync(
        Guid tenantId, string provider, ProviderFailureReport report, CircuitBreakerStatus after,
        CancellationToken ct = default)
    {
        var problem = Classify(report, after);
        if (problem is null || tenantId == Guid.Empty) return;
        try
        {
            var open = await OpenProblemsAsync(tenantId).ConfigureAwait(false);
            if (open.TryGetValue(provider, out var current) && current.Problem == problem) return;

            var fallback = string.IsNullOrWhiteSpace(report.Fallback)
                || string.Equals(report.Fallback, provider, StringComparison.Ordinal)
                ? null
                : report.Fallback.Trim();
            var until = problem == ProviderProblems.NotResponding ? after.CircuitOpenUntil : null;
            await AppendAsync(tenantId, ProviderProblemEventTypes.Reported, provider, problem, fallback, until).ConfigureAwait(false);
            await publisher.PublishAsync(tenantId, new ProviderProblem(provider, problem, fallback, until), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Provider problem for {Provider} in tenant {TenantId} was not told", provider, tenantId);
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
        try
        {
            var open = await OpenProblemsAsync(tenantId).ConfigureAwait(false);
            if (!open.ContainsKey(provider)) return;
            await AppendAsync(tenantId, ProviderProblemEventTypes.Cleared, provider, ProviderProblems.Back, null, null).ConfigureAwait(false);
            await publisher.PublishAsync(tenantId, new ProviderProblem(provider, ProviderProblems.Back, null, null), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Provider {Provider} being back in tenant {TenantId} was not told", provider, tenantId);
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
