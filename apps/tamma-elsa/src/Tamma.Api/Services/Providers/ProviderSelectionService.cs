using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Tamma.Api.Services.Agents;

namespace Tamma.Api.Services.Providers;

/// <summary>Where the provider order came from. Stable strings — they appear in events.</summary>
public static class ProviderSelectionSource
{
    /// <summary>The tenant configured a chain for this role/action (agent config <c>chains</c>); its order is kept.</summary>
    public const string TenantChain = "tenant-chain";
    /// <summary>No tenant chain: the tenant's own agent for the role names a provider; it goes first, the rest are ranked.</summary>
    public const string TenantPersona = "tenant-persona";
    /// <summary>No tenant choice: every candidate ranked by fit and cost.</summary>
    public const string Ranked = "ranked";
}

/// <summary>The ordered providers for one step, with the reason for each position.</summary>
public sealed record ProviderSelection(
    string Role,
    string Action,
    string Source,
    string RequiredTier,
    IReadOnlyList<string> Providers,
    IReadOnlyList<ProviderSelectionEntry> Entries);

public sealed record ProviderSelectionEntry(string Provider, string? Model, string Health, string Rationale);

public interface IProviderSelectionService
{
    Task<ProviderSelection> SelectAsync(Guid? tenantId, string role, string action, CancellationToken ct = default);
}

/// <summary>
/// Story 2-12 (#135) — the runtime source of the engine's provider chain.
/// <list type="number">
///   <item>A chain the tenant configured for the role/action (read by
///     <see cref="IProviderChainResolver"/>: <c>chains[role][action]</c> → <c>chains[role].default</c>
///     → <c>chains.default</c>) wins, in the tenant's order; circuit-open entries move last.</item>
///   <item>Otherwise, when the tenant's own agent for the role names a provider, that provider
///     goes first.</item>
///   <item>Everything else — the tenant's usable providers, <c>Llm:DefaultProviderChain</c> and the
///     platform defaults — is ranked by <see cref="ProviderRanking"/> (fit, then cost, then health).</item>
/// </list>
/// </summary>
public sealed class ProviderSelectionService : IProviderSelectionService
{
    public const string DefaultChainConfigKey = "Llm:DefaultProviderChain";
    internal static readonly string[] PlatformDefaults = ["anthropic", "openai", "openrouter"];

    private readonly IProviderChainResolver _chains;
    private readonly ICircuitBreakerService _breaker;
    private readonly ITenantProviderAvailability _availability;
    private readonly IAgentResolverService _agents;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ProviderSelectionService> _logger;

    public ProviderSelectionService(
        IProviderChainResolver chains,
        ICircuitBreakerService breaker,
        ITenantProviderAvailability availability,
        IAgentResolverService agents,
        IConfiguration configuration,
        ILogger<ProviderSelectionService> logger)
    {
        _chains = chains;
        _breaker = breaker;
        _availability = availability;
        _agents = agents;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<ProviderSelection> SelectAsync(Guid? tenantId, string role, string action, CancellationToken ct = default)
    {
        role = string.IsNullOrWhiteSpace(role) ? "developer" : role.Trim();
        action = string.IsNullOrWhiteSpace(action) ? "default" : action.Trim();
        var required = ProviderRanking.RequiredTier(role, action);

        // 1. Tenant-configured chain wins.
        var chain = await _chains.ResolveAsync(tenantId, role, action, ct).ConfigureAwait(false);
        var configured = chain.Ordered.Concat(chain.Skipped).ToList();
        if (configured.Count > 0)
        {
            var entries = configured
                .Select(e => new ProviderSelectionEntry(
                    e.Provider.Provider,
                    e.Provider.Model,
                    e.CircuitOpen ? "circuit-open" : e.Reason == ChainReason.HalfOpenProbeCandidate ? "half-open" : "healthy",
                    $"tenant chain position {e.Provider.Priority + 1}"))
                .DistinctBy(e => e.Provider.ToLowerInvariant())
                .ToList();
            return new ProviderSelection(role, action, ProviderSelectionSource.TenantChain,
                ProviderRanking.Wire(required), entries.Select(e => e.Provider).ToList(), entries);
        }

        // 2. The tenant's own agent for the role.
        string? personaProvider = null;
        try
        {
            var persona = await _agents.ResolveAsync(tenantId, role).ConfigureAwait(false);
            if (persona.Source.StartsWith("tenant", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(persona.Provider))
                personaProvider = persona.Provider.Trim().ToLowerInvariant();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "No agent persona for role {Role}; ranking without one", role);
        }

        // 3. Rank the rest.
        var candidates = new List<string>();
        if (tenantId is Guid tid && tid != Guid.Empty)
            candidates.AddRange(await _availability.ListUsableAsync(tid, ct).ConfigureAwait(false));
        candidates.AddRange(_configuration.GetSection(DefaultChainConfigKey).Get<string[]>() ?? []);
        candidates.AddRange(PlatformDefaults);
        if (personaProvider is not null)
            candidates.RemoveAll(c => string.Equals(c?.Trim(), personaProvider, StringComparison.OrdinalIgnoreCase));

        var health = new Dictionary<string, CircuitBreakerState>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in candidates.Append(personaProvider).Where(p => !string.IsNullOrWhiteSpace(p))
                     .Select(p => p!.Trim().ToLowerInvariant()).Distinct())
        {
            var status = await _breaker.GetStateAsync(p, tenantId, ct).ConfigureAwait(false);
            health[p] = status.State;
        }

        var ranked = ProviderRanking.Rank(candidates, required, health);
        var result = new List<ProviderSelectionEntry>();
        if (personaProvider is not null)
        {
            var state = health.TryGetValue(personaProvider, out var s) ? s : CircuitBreakerState.Closed;
            var personaEntry = new ProviderSelectionEntry(personaProvider, null,
                state == CircuitBreakerState.Closed ? "healthy" : state == CircuitBreakerState.HalfOpen ? "half-open" : "circuit-open",
                "the tenant's agent for this role names this provider");
            // An open circuit still never goes first.
            if (state == CircuitBreakerState.Open)
            {
                result.AddRange(ranked.Select(ToEntry));
                result.Add(personaEntry);
            }
            else
            {
                result.Add(personaEntry);
                result.AddRange(ranked.Select(ToEntry));
            }
        }
        else
        {
            result.AddRange(ranked.Select(ToEntry));
        }

        return new ProviderSelection(role, action,
            personaProvider is null ? ProviderSelectionSource.Ranked : ProviderSelectionSource.TenantPersona,
            ProviderRanking.Wire(required), result.Select(e => e.Provider).ToList(), result);
    }

    private static ProviderSelectionEntry ToEntry(RankedProvider r) => new(r.Provider, null, r.Health, r.Rationale);
}
