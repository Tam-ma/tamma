using System.Globalization;

namespace Tamma.Api.Services.Providers;

/// <summary>How capable a model must be for a step. Ordered: a higher tier also covers lower ones.</summary>
public enum ProviderFitTier { Fast = 0, Balanced = 1, Frontier = 2 }

/// <summary>What the ranking knows about one provider: the best tier it offers and its blended price.</summary>
/// <param name="Tier">The best tier of the provider's default model.</param>
/// <param name="CostPerMillionTokens">USD per 1M tokens, the average of input and output price.</param>
public sealed record ProviderProfile(ProviderFitTier Tier, decimal CostPerMillionTokens);

/// <summary>One ranked provider with why it sits where it does.</summary>
public sealed record RankedProvider(
    string Provider,
    ProviderFitTier Tier,
    decimal CostPerMillionTokens,
    bool Fits,
    string Health,
    string Rationale);

/// <summary>
/// Story 2-12 (#135) — cost-aware, fit-aware provider ranking. Pure and deterministic.
/// <list type="number">
///   <item>Each action needs a tier (<see cref="RequiredTier"/>): planning, design, review and
///     root-cause work need a frontier model; summaries, triage and status reports run on a fast
///     one; the rest need a balanced one.</item>
///   <item>Providers whose best tier covers that need come first, cheapest first — so simple
///     steps go to cheap providers and hard steps to the cheapest provider that can do them.</item>
///   <item>Providers that do not fit follow, most capable first, as fallback.</item>
///   <item>Circuit-open providers go last; half-open ones (a probe) after the healthy ones.
///     Ties keep the candidate order.</item>
/// </list>
/// </summary>
public static class ProviderRanking
{
    /// <summary>Prices are the list prices of each provider's default model (see
    /// <see cref="ProviderPricingService"/>). Unknown providers rank as balanced and costly so a
    /// known, priced provider is preferred.</summary>
    private static readonly IReadOnlyDictionary<string, ProviderProfile> Profiles =
        new Dictionary<string, ProviderProfile>(StringComparer.OrdinalIgnoreCase)
        {
            ["anthropic"] = new(ProviderFitTier.Frontier, 9.00m),   // claude-sonnet-4: $3 in / $15 out
            ["claude-code"] = new(ProviderFitTier.Frontier, 9.00m),
            ["openai"] = new(ProviderFitTier.Frontier, 6.25m),      // gpt-4o: $2.50 / $10
            ["google"] = new(ProviderFitTier.Frontier, 5.63m),      // gemini pro: $1.25 / $10
            ["gemini"] = new(ProviderFitTier.Frontier, 5.63m),
            ["azure-openai"] = new(ProviderFitTier.Frontier, 6.25m),
            ["openrouter"] = new(ProviderFitTier.Balanced, 3.00m),
            ["z-ai"] = new(ProviderFitTier.Balanced, 1.40m),         // glm-4: $0.60 / $2.20
            ["moonshot"] = new(ProviderFitTier.Balanced, 1.55m),     // kimi: $0.60 / $2.50
            ["together"] = new(ProviderFitTier.Balanced, 0.88m),
            ["deepseek"] = new(ProviderFitTier.Balanced, 0.69m),     // deepseek-chat: $0.27 / $1.10
            ["groq"] = new(ProviderFitTier.Balanced, 0.69m),
            ["local-llm"] = new(ProviderFitTier.Fast, 0m),
            ["ollama"] = new(ProviderFitTier.Fast, 0m),
            ["lmstudio"] = new(ProviderFitTier.Fast, 0m),
            ["scripted"] = new(ProviderFitTier.Fast, 0m),
        };

    private static readonly ProviderProfile UnknownProfile = new(ProviderFitTier.Balanced, 50m);

    private static readonly string[] FrontierPrefixes =
    [
        "plan-", "design-", "code-review", "review-design", "review-migration", "review-feasibility",
        "threat-model", "propose-design", "decompose-issue", "write-adr", "assess-technical-risk",
        "assess-vulnerability", "analyze-security-incident", "diagnose-incident", "debug-rootcause",
        "incident-rootcause", "resolve-conflicts",
    ];

    private static readonly string[] FastPrefixes =
    [
        "summarize-", "triage-", "score-ambiguity", "report-status", "synthesize-standup",
        "track-impediments", "update-changelog", "write-release-notes", "collect-telemetry",
        "query-data", "context-scan",
    ];

    public static ProviderProfile ProfileOf(string provider)
        => Profiles.TryGetValue(Canonical(provider), out var p) ? p : UnknownProfile;

    /// <summary>The catalog key for a provider name or alias (<c>zai</c> → <c>z-ai</c>,
    /// <c>local</c> → <c>local-llm</c>), lower-cased. Unknown names are returned trimmed.</summary>
    public static string Canonical(string provider)
    {
        var key = ProviderCatalog.Resolve(provider)?.Key ?? ProviderCatalog.ResolveNonHttp(provider)?.Key ?? provider;
        return key.Trim().ToLowerInvariant();
    }

    /// <summary>The tier an action needs. Role is accepted for future per-role rules; today the
    /// action alone decides, with the architect role always needing a frontier model.</summary>
    public static ProviderFitTier RequiredTier(string? role, string? action)
    {
        var a = (action ?? "").Trim().ToLowerInvariant();
        if (FrontierPrefixes.Any(a.StartsWith)) return ProviderFitTier.Frontier;
        if (FastPrefixes.Any(a.StartsWith)) return ProviderFitTier.Fast;
        if (string.Equals(role?.Trim(), "architect", StringComparison.OrdinalIgnoreCase)) return ProviderFitTier.Frontier;
        return ProviderFitTier.Balanced;
    }

    /// <summary>Rank <paramref name="candidates"/> (distinct, case-insensitive) for a step needing
    /// <paramref name="required"/>. <paramref name="health"/> maps a provider to its breaker state;
    /// a missing entry counts as closed.</summary>
    public static IReadOnlyList<RankedProvider> Rank(
        IReadOnlyList<string> candidates,
        ProviderFitTier required,
        IReadOnlyDictionary<string, CircuitBreakerState> health)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(health);

        var distinct = candidates
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(Canonical)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return distinct
            .Select((p, index) =>
            {
                var profile = ProfileOf(p);
                var state = health.TryGetValue(p, out var s) ? s : CircuitBreakerState.Closed;
                return (p, index, profile, state, fits: profile.Tier >= required);
            })
            .OrderBy(x => HealthRank(x.state))
            .ThenByDescending(x => x.fits)
            .ThenBy(x => x.fits ? x.profile.CostPerMillionTokens : 0m)
            .ThenByDescending(x => x.fits ? 0 : (int)x.profile.Tier)
            .ThenBy(x => x.fits ? 0m : x.profile.CostPerMillionTokens)
            .ThenBy(x => x.index)
            .Select(x => new RankedProvider(
                x.p, x.profile.Tier, x.profile.CostPerMillionTokens, x.fits, HealthName(x.state),
                Rationale(x.fits, required, x.profile, x.state)))
            .ToList();
    }

    private static int HealthRank(CircuitBreakerState s) => s switch
    {
        CircuitBreakerState.Closed => 0,
        CircuitBreakerState.HalfOpen => 1,
        _ => 2,
    };

    private static string HealthName(CircuitBreakerState s) => s switch
    {
        CircuitBreakerState.Closed => "healthy",
        CircuitBreakerState.HalfOpen => "half-open",
        _ => "circuit-open",
    };

    private static string Rationale(bool fits, ProviderFitTier required, ProviderProfile profile, CircuitBreakerState state)
    {
        var cost = profile.CostPerMillionTokens.ToString("0.00", CultureInfo.InvariantCulture);
        var fit = fits
            ? $"fits {Wire(required)} (offers {Wire(profile.Tier)}), ${cost}/1M tokens"
            : $"fallback: offers {Wire(profile.Tier)}, step needs {Wire(required)}, ${cost}/1M tokens";
        return state == CircuitBreakerState.Closed ? fit : $"{fit}; {HealthName(state)}";
    }

    public static string Wire(ProviderFitTier tier) => tier switch
    {
        ProviderFitTier.Fast => "fast",
        ProviderFitTier.Frontier => "frontier",
        _ => "balanced",
    };
}
