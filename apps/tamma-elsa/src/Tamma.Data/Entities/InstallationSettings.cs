using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Tamma.Data.Entities;

/// <summary>
/// Settings for one GitHub App installation (Story 18-4 AC5), stored as jsonb on
/// <c>github_installations.settings</c>.
/// <list type="bullet">
///   <item><see cref="DefaultBranch"/> — the branch runs start from and open pull requests
///     against. Null means "main", the engine's default.</item>
///   <item><see cref="AutoRun"/> — whether the ADL loop picks up issues on its own. Off means
///     only runs a person starts.</item>
///   <item><see cref="TriggerLabels"/> — labels that mark an issue for the ADL loop. Empty
///     means the loop's own labels (<c>tamma:auto</c>).</item>
/// </list>
/// </summary>
public sealed record InstallationSettings
{
    public const int MaxTriggerLabels = 20;
    public const int MaxLabelLength = 50;
    public const int MaxBranchLength = 255;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    // Git ref rules that matter for a branch name typed in a form: no spaces, control
    // characters, "..", "~^:?*[\", no leading "-" or "/", no trailing "/" or ".lock".
    private static readonly Regex BranchPattern = new(
        @"^(?!-)(?!/)(?!.*\.\.)(?!.*//)(?!.*@\{)(?!.*\.lock$)(?!.*/$)(?!.*\.$)[^\s~^:?*\[\\\x00-\x1f\x7f]+$",
        RegexOptions.Compiled);

    public static InstallationSettings Default { get; } = new();

    public string? DefaultBranch { get; init; }
    public bool AutoRun { get; init; } = true;
    public IReadOnlyList<string> TriggerLabels { get; init; } = [];

    /// <summary>Reads the stored jsonb; a missing or unreadable value is the default.</summary>
    public static InstallationSettings Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Default;
        try
        {
            var parsed = JsonSerializer.Deserialize<InstallationSettings>(json, JsonOptions) ?? Default;
            return parsed with { TriggerLabels = parsed.TriggerLabels ?? [] };
        }
        catch (JsonException)
        {
            return Default;
        }
    }

    /// <summary>
    /// The parts of <c>git check-ref-format --branch</c> a form can hit: the character
    /// rules above, no segment that starts with "." or ends with ".lock", and not "@" or HEAD.
    /// </summary>
    public static bool IsValidBranch(string branch) =>
        branch.Length <= MaxBranchLength
        && BranchPattern.IsMatch(branch)
        && branch != "@"
        && !string.Equals(branch, "HEAD", StringComparison.Ordinal)
        && branch.Split('/').All(seg => seg.Length > 0 && !seg.StartsWith('.') && !seg.EndsWith(".lock", StringComparison.Ordinal));

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>
    /// Trims the values, drops empty and duplicate labels (case-insensitive), and turns a
    /// blank branch into null. Returns the error code when a value is not allowed.
    /// </summary>
    public static (InstallationSettings? Settings, string? Error) Normalize(
        string? defaultBranch, bool autoRun, IEnumerable<string?>? triggerLabels)
    {
        var branch = string.IsNullOrWhiteSpace(defaultBranch) ? null : defaultBranch.Trim();
        if (branch is not null && !IsValidBranch(branch))
            return (null, "invalid_default_branch");

        var labels = new List<string>();
        foreach (var raw in triggerLabels ?? [])
        {
            var label = raw?.Trim();
            if (string.IsNullOrEmpty(label)) continue;
            if (label.Length > MaxLabelLength || label.Any(char.IsControl) || label.Contains(','))
                return (null, "invalid_trigger_label");
            if (!labels.Contains(label, StringComparer.OrdinalIgnoreCase)) labels.Add(label);
        }
        if (labels.Count > MaxTriggerLabels)
            return (null, "too_many_trigger_labels");

        return (new InstallationSettings { DefaultBranch = branch, AutoRun = autoRun, TriggerLabels = labels }, null);
    }
}
