using System.Text.RegularExpressions;

namespace Tamma.Core.CodeReview;

/// <summary>
/// The shape of a model id the runner accepts and reports (result.json <c>agent_model</c>, the
/// review plan's <c>model</c>): letters, digits, <c>. _ : / -</c>, and an optional
/// <c>[suffix]</c> such as <c>[1m]</c>. Anything else is not a model id.
/// </summary>
public static partial class ModelIds
{
    // \z, not $: in .NET, $ also matches before a final line break.
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._:/-]{0,99}(\[[0-9A-Za-z]{1,16}\])?\z")]
    private static partial Regex ModelIdPattern();

    public static bool IsModelId(string? value) => value is not null && ModelIdPattern().IsMatch(value);

    /// <summary>The model without its <c>[suffix]</c>, lower case: two ids name the same model when these match.</summary>
    public static string Base(string model)
    {
        var bracket = model.IndexOf('[');
        return (bracket < 0 ? model : model[..bracket]).Trim().ToLowerInvariant();
    }

    public static bool SameModel(string a, string b) => Base(a) == Base(b);
}

/// <summary>Which model a reviewer runs on, and whether it is independent of the author's.</summary>
/// <param name="Model">The model the review run is asked to use; null = no choice (the runner's default).</param>
/// <param name="Listed">True when <see cref="Model"/> is one of the listed reviewer models.</param>
/// <param name="Independent">True when it is known to differ from the author's model, false when it is
/// known to be the same, null when the author's model is not known.</param>
public sealed record ReviewerModelChoice(string? Model, bool Listed, bool? Independent);

/// <summary>
/// Port of Tamma Desktop #503: a review runs on a different model than the one that wrote the
/// change. The reviewer takes the first listed model that is not the author's. When every listed
/// model is the author's, the review runs on the runner's default and the choice says it is not
/// independent, so the fallback is visible. Pure.
/// </summary>
public static class ReviewerModels
{
    /// <summary>The configuration key holding the reviewer models, best first (comma separated).</summary>
    public const string ConfigKey = "Tamma:Review:Models";

    /// <summary>The listed reviewer models when none are configured, best first.</summary>
    public static readonly IReadOnlyList<string> Defaults = new[] { "claude-opus-5-5", "claude-sonnet-5-5" };

    /// <summary>The configured list (comma separated), keeping only model ids; the defaults when none is left.</summary>
    public static IReadOnlyList<string> Read(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured)) return Defaults;
        var models = configured.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(ModelIds.IsModelId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return models.Length == 0 ? Defaults : models;
    }

    public static ReviewerModelChoice Choose(string? authorModel, IReadOnlyList<string> listed)
    {
        ArgumentNullException.ThrowIfNull(listed);
        var author = ModelIds.IsModelId(authorModel) ? authorModel : null;
        if (author is null)
            return listed.Count == 0 ? new(null, false, null) : new(listed[0], true, null);

        var other = listed.FirstOrDefault(m => !ModelIds.SameModel(m, author));
        return other is null
            ? new(null, false, false)
            : new(other, true, true);
    }
}
