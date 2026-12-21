namespace Tamma.Core.Documents.Types;

/// <summary>
/// The labels triage writes. Tamma only ever writes labels that start with <c>tamma:</c>;
/// labels people set are read as hints and never count as a triage result.
///
/// <para>An issue is <b>triaged</b> when it has a <c>tamma:</c> kind label and a
/// <c>tamma:</c> automation label (for example <c>tamma:backend-bug</c> +
/// <c>tamma:auto</c>). Split children are created with both, so they are never triaged
/// again.</para>
/// </summary>
public static class TriageLabels
{
    public const string Prefix = "tamma:";

    /// <summary>Set while triage runs on the issue; removed when it ends.</summary>
    public const string Triaging = "tamma:triaging";

    /// <summary>Set on a parent issue that was split into child issues.</summary>
    public const string Split = "tamma:split";

    public const string Auto = "tamma:auto";
    public const string Assist = "tamma:assist";
    public const string NeedsHuman = "tamma:needs-human";

    /// <summary>Set when triage itself failed.</summary>
    public const string Error = "tamma:error";

    /// <summary>Set on a bug or investigation whose root cause is not yet known (routes work to debug).</summary>
    public const string CauseUnknown = "tamma:cause-unknown";

    /// <summary>
    /// Closed set of canonical final <c>tamma:</c> labels allowed on a <c>labels.write</c>
    /// directive (excludes the transient <see cref="Triaging"/> marker).
    /// </summary>
    public static readonly IReadOnlySet<string> AllowedFinalLabels = BuildAllowedFinalLabels();

    /// <summary>
    /// Closed set of all canonical <c>tamma:</c> labels (matches Desktop's <c>ALLOWED_TAMMA_LABELS</c>).
    /// </summary>
    public static readonly IReadOnlySet<string> AllowedLabels = BuildAllowedLabels();

    public static string ForKind(TriageKind kind) => Prefix + kind.ToWire();
    public static string ForPriority(TriagePriority priority) => Prefix + priority.ToLabel();
    public static string ForAutomation(TriageAutomation automation) => Prefix + automation.ToLabel();

    public static bool IsAllowedLabel(string? label)
        => label is not null && AllowedLabels.Contains(label);

    public static bool IsAllowedFinalLabel(string? label)
        => label is not null && AllowedFinalLabels.Contains(label);

    /// <summary>
    /// Validates final triage labels for a <c>labels.write</c> directive against
    /// <see cref="AllowedFinalLabels"/>, deduplicating in order. Fails closed to
    /// <c>[tamma:error]</c> when <paramref name="labels"/> is null, empty, or contains any
    /// label outside the closed allowlist (including non-<c>tamma:</c> labels or
    /// <c>tamma:triaging</c>).
    /// </summary>
    public static IReadOnlyList<string> ValidateFinalLabels(IEnumerable<string>? labels)
    {
        if (labels is null) return new[] { Error };
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var label in labels)
        {
            if (label is null || !AllowedFinalLabels.Contains(label))
                return new[] { Error };
            if (seen.Add(label))
                result.Add(label);
        }
        return result.Count == 0 ? new[] { Error } : result;
    }

    private static HashSet<string> BuildAllowedFinalLabels()
    {
        var set = new HashSet<string>(StringComparer.Ordinal) { Split, Error, CauseUnknown };
        foreach (var kind in Enum.GetValues<TriageKind>()) set.Add(ForKind(kind));
        foreach (var priority in Enum.GetValues<TriagePriority>()) set.Add(ForPriority(priority));
        foreach (var automation in Enum.GetValues<TriageAutomation>()) set.Add(ForAutomation(automation));
        return set;
    }

    private static HashSet<string> BuildAllowedLabels()
    {
        var set = new HashSet<string>(AllowedFinalLabels, StringComparer.Ordinal) { Triaging };
        return set;
    }

    /// <summary>
    /// The labels for a decision. Unknown values are left out; an unknown automation level
    /// becomes <c>tamma:needs-human</c> (fail closed).
    /// </summary>
    public static IReadOnlyList<string> ForDecision(string? kind, string? priority, string? automation)
    {
        var labels = new List<string>();
        if (TriageVocabulary.TryParseKind(kind, out var k)) labels.Add(ForKind(k));
        if (TriageVocabulary.TryParsePriority(priority, out var p)) labels.Add(ForPriority(p));
        labels.Add(TriageVocabulary.TryParseAutomation(automation, out var a) ? ForAutomation(a) : NeedsHuman);
        return labels;
    }

    private static readonly System.Text.RegularExpressions.Regex s_partOf = new(
        @"^Part of #(?<number>\d+)[ \t\r]*$",
        System.Text.RegularExpressions.RegexOptions.Multiline);

    public static int? ParentNumber(string? body)
    {
        var matches = s_partOf.Matches(body ?? "");
        return matches.Count > 0 && int.TryParse(matches[^1].Groups["number"].Value, out var parent) && parent > 0
            ? parent
            : null;
    }

    private static readonly System.Text.RegularExpressions.Regex s_blockedBy = new(
        @"^\s*Blocked by\s+(?<refs>#\d+(?:\s*,\s*#\d+)*)\s*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Multiline);

    /// <summary>
    /// The issue numbers a split child waits for, read from its <c>Blocked by #13, #14</c>
    /// body line (written when the child was created).
    /// </summary>
    public static IReadOnlyList<int> BlockedByNumbers(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return Array.Empty<int>();
        var numbers = new List<int>();
        foreach (System.Text.RegularExpressions.Match m in s_blockedBy.Matches(body))
            foreach (var part in m.Groups["refs"].Value.Split(','))
                if (int.TryParse(part.Trim().TrimStart('#'), out var n) && n > 0)
                    numbers.Add(n);
        return numbers;
    }

    /// <summary>True when the labels mark a parent issue that triage split into child issues.</summary>
    public static bool IsSplitParent(IEnumerable<string>? labels)
        => (labels ?? Array.Empty<string>()).Any(l => string.Equals(l.Trim(), Split, StringComparison.OrdinalIgnoreCase));

    public static bool IsTammaLabel(string? label)
        => (label ?? "").Trim().StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the labels hold a <c>tamma:</c> kind and a <c>tamma:</c> automation level.</summary>
    public static bool IsTriaged(IEnumerable<string>? labels)
    {
        var tamma = (labels ?? Array.Empty<string>()).Where(IsTammaLabel).ToList();
        return tamma.Any(l => TriageVocabulary.TryParseKind(l, out _))
            && tamma.Any(l => TriageVocabulary.TryParseAutomation(l, out _));
    }

    /// <summary>
    /// True when triage should leave the issue alone: it is triaged, triage is running on it,
    /// or triage already handed it to a person or failed on it.
    /// </summary>
    public static bool SkipTriage(IEnumerable<string>? labels)
    {
        var list = (labels ?? Array.Empty<string>()).ToList();
        return IsTriaged(list)
            || list.Any(l => string.Equals(l.Trim(), Triaging, StringComparison.OrdinalIgnoreCase)
                          || string.Equals(l.Trim(), NeedsHuman, StringComparison.OrdinalIgnoreCase)
                          || string.Equals(l.Trim(), Error, StringComparison.OrdinalIgnoreCase));
    }
}
