using System.Globalization;
using System.Text.RegularExpressions;

namespace Tamma.Core.Providers;

/// <summary>
/// Port of tamma-desktop #540 — which models Tamma runs without being told to.
///
/// <para><b>Weak.</b> A model is weak when it is small by name (14B parameters or fewer, or
/// counted in millions: <c>qwen2.5:7b</c>, <c>mistral7b</c>, <c>gemma3n:e4b</c>,
/// <c>smollm2:135m</c>; the largest count in the name is the size, so <c>30b-a3b</c> is 30B and
/// <c>8x7b</c> is 56B), or when it may run locally and its size is not known. This fails
/// closed: on a local provider (<c>ollama</c>, <c>lmstudio</c>, …) a model counts as weak
/// unless its prefix names a hosted service (<c>anthropic/</c>, <c>openai/</c>, …). A model
/// in <see cref="KnownWindows"/> is never weak.</para>
///
/// <para><b>Context window.</b> The smallest current window Tamma knows for the model: a
/// seeded model first, then the hosted vendor's smallest window (by provider, or by the
/// model's prefix on a router), then 8,192 for a model that may run locally.</para>
///
/// <para>Both are only ever applied to a model nobody named: a model the call asked for, or
/// the tenant set for the provider, always runs (the person's choice stands).</para>
/// </summary>
public static class ModelStanding
{
    /// <summary>Failure code: the only model left is a weak one nobody named.</summary>
    public const string WeakerModelOnly = "WEAKER_MODEL_ONLY";

    /// <summary>Failure code: the prompt and the reply do not fit the model's window.</summary>
    public const string ContextTooSmall = "CONTEXT_TOO_SMALL";

    /// <summary>The non-transient body status of both refusals, so the chain moves on.</summary>
    public const int RefusalHttpStatus = 422;

    /// <summary>Reply room assumed when the call sets no reply cap.</summary>
    public const int DefaultReplyTokens = 2048;

    /// <summary>The window of a model that may run locally (fails closed).</summary>
    public const int LocalWindow = 8192;

    private static readonly HashSet<string> LocalProviders = new(StringComparer.OrdinalIgnoreCase)
    {
        "ollama", "lmstudio", "lm-studio", "local", "local-llm", "jan", "llama.cpp", "localai", "vllm", "mlx",
    };

    // Hosted services only. A model family's org ("qwen/", "meta-llama/", "mistralai/") is not
    // here: local runners name models by it too, so it says nothing about where a model runs.
    private static readonly HashSet<string> HostedPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "anthropic", "openai", "google", "vertex", "gemini", "moonshotai", "moonshot", "kimi",
        "x-ai", "xai", "cohere", "z-ai", "zai", "amazon", "perplexity", "azure", "bedrock", "groq",
        "together", "fireworks",
    };

    /// <summary>Seeded windows by model name prefix (lower case). Owner to confirm.</summary>
    public static readonly IReadOnlyList<(string Prefix, int Window)> KnownWindows = new[]
    {
        ("claude-fable", 200_000), ("claude-opus", 200_000), ("claude-sonnet", 200_000), ("claude-haiku", 200_000),
        ("fable", 200_000), ("opus", 200_000), ("sonnet", 200_000),
        ("gpt-6.2-astra", 400_000), ("gpt-6.2-sol", 400_000), ("gpt-6.1-terra", 400_000),
        ("gemini-4-neon", 1_048_576), ("gemini-4-carbon", 1_048_576), ("gemini-4-hydrogen", 1_048_576),
        ("kimi-k3.1-pro", 262_144), ("kimi-k2", 131_072),
    };

    // A parameter count in the name: "7b", "e4b", "1.5b", "135m", "8x7b" (experts × size) — not
    // a version ("4o", "3.5").
    private static readonly Regex SizePattern = new(
        @"(?<![0-9.])(?:(?<mult>[0-9]+)x)?(?<n>[0-9]+(?:\.[0-9]+)?)(?<u>[bm])(?![a-z0-9])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));

    /// <summary>True when <paramref name="model"/> on <paramref name="provider"/> is weak.</summary>
    public static bool IsWeak(string? provider, string? model)
    {
        var (prefix, name) = Split(model);
        if (string.IsNullOrWhiteSpace(name))
            return IsLocal(provider, prefix); // a local provider with no model at all is weak
        if (Seeded(name) is not null) return false;

        if (ParamsInBillions(name) is { } billions) return billions <= 14m;

        // Size unknown: weak when it may run locally, unless its prefix names a hosted service.
        return IsLocal(provider, prefix) && !(prefix is not null && HostedPrefixes.Contains(prefix));
    }

    /// <summary>The smallest current window Tamma knows for the model.</summary>
    public static int WindowOf(string? provider, string? model)
    {
        var (prefix, name) = Split(model);
        if (!string.IsNullOrWhiteSpace(name) && Seeded(name) is { } seeded) return seeded;

        if (IsLocal(provider, prefix) && !(prefix is not null && HostedPrefixes.Contains(prefix)))
            return LocalWindow;
        if (prefix is not null && HostedPrefixes.Contains(prefix))
            return VendorWindow(prefix);
        return VendorWindow(provider);
    }

    /// <summary>Tokens a call needs: its prompt estimate plus its reply cap (or <see cref="DefaultReplyTokens"/>).</summary>
    public static int Needed(int promptTokens, int? replyCap)
        => promptTokens + (replyCap is > 0 ? replyCap.Value : DefaultReplyTokens);

    /// <summary>The refusal message for a weak model nobody named.</summary>
    public static string WeakMessage(string provider, string model)
        => $"The model '{model}' on '{provider}' is a small or local model nobody named, and Tamma does not plan, "
           + "code or review on one by itself. Name it for this provider in the provider settings to use it, "
           + "or add a stronger provider.";

    /// <summary>The refusal message for a prompt that does not fit.</summary>
    public static string ContextMessage(string provider, string model, int needed, int window)
        => $"The prompt and reply need about {needed.ToString(CultureInfo.InvariantCulture)} tokens, and '{model}' on "
           + $"'{provider}' holds {window.ToString(CultureInfo.InvariantCulture)}. Name the model for this provider "
           + "in the provider settings to use it anyway, or add a provider with a larger window.";

    private static int VendorWindow(string? vendor) => vendor?.ToLowerInvariant() switch
    {
        "anthropic" or "anthropic-claude" or "claude" => 200_000,
        "google" or "vertex" or "gemini" or "antigravity" => 1_048_576,
        "moonshotai" or "moonshot" or "kimi" => 131_072,
        _ => 128_000,
    };

    private static bool IsLocal(string? provider, string? prefix)
        => (provider is not null && LocalProviders.Contains(provider))
           || (prefix is not null && LocalProviders.Contains(prefix));

    private static int? Seeded(string name)
    {
        var lower = name.ToLowerInvariant();
        foreach (var (p, w) in KnownWindows)
            if (lower.StartsWith(p, StringComparison.Ordinal)) return w;
        return null;
    }

    // The model's total size: the largest count in its name. "30b-a3b" is 30B with 3B active,
    // and "72b-instruct-1m" is 72B with a 1M context, so the largest count is the size. A count
    // in millions under 50 ("1m", "10m") is a context length, not a size.
    private static decimal? ParamsInBillions(string name)
    {
        decimal? largest = null;
        foreach (Match m in SizePattern.Matches(name))
        {
            if (!decimal.TryParse(m.Groups["n"].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var n)) continue;
            var millions = m.Groups["u"].Value.Equals("m", StringComparison.OrdinalIgnoreCase);
            if (millions && n < 50) continue;
            var billions = millions ? n / 1000m : n;
            if (m.Groups["mult"].Success
                && decimal.TryParse(m.Groups["mult"].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var experts))
                billions *= experts;
            if (billions <= 0) continue;
            largest = largest is null ? billions : Math.Max(largest.Value, billions);
        }
        return largest;
    }

    /// <summary>"ollama/qwen2.5:7b" → ("ollama", "qwen2.5:7b"); "gpt-4o" → (null, "gpt-4o").</summary>
    private static (string? Prefix, string? Name) Split(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return (null, null);
        var trimmed = model.Trim();
        var slash = trimmed.IndexOf('/');
        return slash > 0 ? (trimmed[..slash], trimmed[(slash + 1)..]) : (null, trimmed);
    }
}
