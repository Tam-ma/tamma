using System.Text.Json.Serialization;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>On the wire: the decider's rating of one open finding (a stuck review loop's settle).</summary>
public sealed class FindingAssessmentReceipt
{
    [JsonPropertyName("id")] public string? Id { get; init; }

    /// <summary><c>data_loss</c> | <c>wrong_results</c> | <c>broken_feature</c> | <c>degraded</c> | <c>cosmetic</c> | <c>internal</c>.</summary>
    [JsonPropertyName("impact")] public string? Impact { get; init; }

    /// <summary><c>common</c> | <c>specific_inputs</c> | <c>rare</c> | <c>theoretical</c>.</summary>
    [JsonPropertyName("probability")] public string? Probability { get; init; }

    /// <summary><c>critical</c> | <c>major</c> | <c>minor</c> | <c>trivial</c>.</summary>
    [JsonPropertyName("severity")] public string? Severity { get; init; }

    [JsonPropertyName("workaround")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Workaround { get; init; }

    [JsonPropertyName("detectable")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Detectable { get; init; }

    [JsonPropertyName("reversible")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Reversible { get; init; }

    /// <summary>True when the finding is an accepted limitation by design.</summary>
    [JsonPropertyName("by_design")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ByDesign { get; init; }

    [JsonPropertyName("impact_reason")] public string? ImpactReason { get; init; }
    [JsonPropertyName("probability_reason")] public string? ProbabilityReason { get; init; }
    [JsonPropertyName("severity_reason")] public string? SeverityReason { get; init; }
}

/// <summary>One open finding's risk, as the cell keeps it: closed values and a short reason per axis.</summary>
public sealed record FindingAssessment(
    string Id, string Impact, string Probability, string Severity,
    bool? Workaround, bool? Detectable, bool? Reversible, bool ByDesign,
    string ImpactReason, string ProbabilityReason, string SeverityReason);

/// <summary>
/// The risk rule for a stuck review loop: every open finding is rated on impact, probability and
/// severity before the loop is settled, and the rating routes the decision. Pure.
///
/// <code>
/// impact:      high = data_loss | wrong_results | broken_feature;  medium = degraded;  low = cosmetic | internal
/// probability: likely = common | specific_inputs;                   unlikely = rare | theoretical
/// critical (severity critical, or high impact and likely) → continue with a direction. The
///   Orchestrator can never accept it as done (the hard guard); only a person can.
/// real impact but unlikely, or likely but low or medium impact → defer as tech debt (a suggested fix is required)
/// low impact and unlikely, or an accepted limitation by design → known issue
/// The worst finding decides the recommendation. The Orchestrator may depart from it with a reason.
/// The reviewer's severity is a floor: the Orchestrator cannot rate a finding below it, and a
/// security finding is critical (<see cref="FloorByReviewer"/>).
/// </code>
/// </summary>
public static class DesktopFindingRisk
{
    public const string Continue = "revise";
    public const string KnownIssue = "known_issue";
    public const string TechDebt = "tech_debt";

    public const int MaxReasonChars = 200;

    public static readonly IReadOnlySet<string> Impacts = new HashSet<string>(StringComparer.Ordinal)
        { "data_loss", "wrong_results", "broken_feature", "degraded", "cosmetic", "internal" };
    public static readonly IReadOnlySet<string> Probabilities = new HashSet<string>(StringComparer.Ordinal)
        { "common", "specific_inputs", "rare", "theoretical" };
    public static readonly IReadOnlySet<string> Severities = new HashSet<string>(StringComparer.Ordinal)
        { "critical", "major", "minor", "trivial" };

    private static readonly IReadOnlySet<string> HighImpact = new HashSet<string>(StringComparer.Ordinal) { "data_loss", "wrong_results", "broken_feature" };
    private static readonly IReadOnlySet<string> LowImpact = new HashSet<string>(StringComparer.Ordinal) { "cosmetic", "internal" };
    private static readonly IReadOnlySet<string> Likely = new HashSet<string>(StringComparer.Ordinal) { "common", "specific_inputs" };

    /// <summary>
    /// The assessment of every open finding, or null when any open finding is unrated or a rating
    /// is not a closed value (the decider then cannot accept: the person decides).
    /// </summary>
    public static IReadOnlyList<FindingAssessment>? Read(IReadOnlyList<FindingAssessmentReceipt>? raw, IReadOnlyList<string> openIds)
    {
        if (raw is null) return null;
        var byId = new Dictionary<string, FindingAssessment>(StringComparer.Ordinal);
        foreach (var a in raw)
        {
            if (a?.Id is null || !Impacts.Contains(a.Impact ?? string.Empty) || !Probabilities.Contains(a.Probability ?? string.Empty)
                || !Severities.Contains(a.Severity ?? string.Empty))
                return null;
            byId[a.Id] = new FindingAssessment(a.Id, a.Impact!, a.Probability!, a.Severity!, a.Workaround, a.Detectable, a.Reversible,
                a.ByDesign == true, Short(a.ImpactReason), Short(a.ProbabilityReason), Short(a.SeverityReason));
        }
        return openIds.All(byId.ContainsKey) ? openIds.Select(id => byId[id]).ToList() : null;
    }

    /// <summary>
    /// The reviewer's view is a floor: per finding, the severity is the higher of the Orchestrator's
    /// rating and the reviewer's (<c>review_issues</c>), and a security finding is critical. So a
    /// reviewer-critical or security finding always reaches the critical guard, whatever the
    /// Orchestrator rates it. A raised rating says so in its severity reason.
    /// </summary>
    public static IReadOnlyList<FindingAssessment> FloorByReviewer(IReadOnlyList<FindingAssessment> assessed, IReadOnlyList<SettleIssue> issues)
    {
        // A finding id listed more than once: every entry is a floor, so the most severe one counts.
        var byId = issues.GroupBy(i => i.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        return assessed.Select(a => byId.TryGetValue(a.Id, out var entries) ? entries.Aggregate(a, Floor) : a).ToList();
    }

    private static FindingAssessment Floor(FindingAssessment a, SettleIssue issue)
    {
        var security = IsSecurity(issue.Category);
        var reviewer = security ? "critical" : ReviewerSeverity(issue.Severity);
        if (SeverityRank(reviewer) >= SeverityRank(a.Severity)) return a;
        var why = security ? "a security finding" : $"the reviewer rated it {reviewer}";
        return a with { Severity = reviewer, SeverityReason = Short($"raised from {a.Severity}: {why}. {a.SeverityReason}") };
    }

    /// <summary>
    /// The reviewer's own view makes this finding critical: rated critical, or an open (not minor)
    /// security finding. Only a person can accept it, in any settle. (A stuck loop's settle is
    /// stricter: <see cref="FloorByReviewer"/> makes every security finding critical.)
    /// </summary>
    public static bool IsCriticalByReviewer(SettleIssue i)
        => ReviewerSeverity(i.Severity) == "critical" || (IsSecurity(i.Category) && DesktopReviewSettle.IsOpen(i.Severity));

    /// <summary>A security finding (security, appsec, vulnerability, …): only a person can accept it as done.</summary>
    public static bool IsSecurity(string? category)
        => category is not null
           && (category.Contains("secur", StringComparison.OrdinalIgnoreCase) || category.Contains("vuln", StringComparison.OrdinalIgnoreCase)
               || category.Contains("appsec", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A reviewer's severity on this scale (reviewers report critical|major|minor|style or
    /// critical|high|medium|low). Fails closed like <see cref="DesktopReviewSettle.IsOpen"/>: a
    /// missing or unknown severity is major, never trivial.
    /// </summary>
    public static string ReviewerSeverity(string? severity) => severity?.Trim().ToLowerInvariant() switch
    {
        "critical" or "blocker" => "critical",
        "major" or "high" => "major",
        "minor" or "medium" => "minor",
        "low" or "trivial" or "nit" or "suggestion" or "style" or "info" => "trivial",
        _ => "major",
    };

    public static bool IsCritical(FindingAssessment a)
        => a.Severity == "critical" || (HighImpact.Contains(a.Impact) && Likely.Contains(a.Probability));

    /// <summary>The option one finding calls for.</summary>
    public static string RecommendFor(FindingAssessment a)
    {
        if (IsCritical(a)) return Continue;
        if (a.ByDesign) return KnownIssue;
        var unlikely = !Likely.Contains(a.Probability);
        return LowImpact.Contains(a.Impact) && unlikely ? KnownIssue : TechDebt;
    }

    /// <summary>The worst finding decides: continue over tech debt over known issue. No findings: known issue.</summary>
    public static string Recommend(IReadOnlyList<FindingAssessment> assessments)
    {
        var each = assessments.Select(RecommendFor).ToList();
        return each.Contains(Continue) ? Continue : each.Contains(TechDebt) ? TechDebt : KnownIssue;
    }

    public const string WhenBacklog = "backlog";
    public const string WhenFixNext = "fix_next";
    public static readonly IReadOnlySet<string> Whens = new HashSet<string>(StringComparer.Ordinal) { WhenBacklog, WhenFixNext };

    /// <summary>When a deferred fix should happen: next (a p0 or p1 finding: major, or real impact and likely) or in the backlog.</summary>
    public static string RecommendWhen(IReadOnlyList<FindingAssessment>? assessments)
        => PriorityOf(assessments) is "p0" or "p1" ? WhenFixNext : WhenBacklog;

    /// <summary>A priority hint for the backlog: p0 (critical) … p3 (low and unlikely).</summary>
    public static string PriorityOf(FindingAssessment a)
    {
        if (IsCritical(a)) return "p0";
        var likely = Likely.Contains(a.Probability);
        if (HighImpact.Contains(a.Impact) || (a.Impact == "degraded" && likely) || a.Severity == "major") return "p1";
        if (a.Impact == "degraded" || likely) return "p2";
        return "p3";
    }

    /// <summary>The worst priority among the findings (p0 is worst).</summary>
    public static string? PriorityOf(IReadOnlyList<FindingAssessment>? assessments)
        => assessments is { Count: > 0 } list ? list.Select(PriorityOf).Min(StringComparer.Ordinal) : null;

    /// <summary>The worst severity among the findings.</summary>
    public static string? SeverityOf(IReadOnlyList<FindingAssessment>? assessments)
        => assessments is { Count: > 0 } list
            ? list.Select(a => a.Severity).OrderBy(SeverityRank).First()
            : null;

    private static int SeverityRank(string s) => s switch { "critical" => 0, "major" => 1, "minor" => 2, _ => 3 };

    /// <summary>One line per finding for a person card or an issue body.</summary>
    public static string Describe(FindingAssessment a)
        => $"{a.Id}: impact {a.Impact}{Why(a.ImpactReason)}; probability {a.Probability}{Why(a.ProbabilityReason)}; "
           + $"severity {a.Severity}{Why(a.SeverityReason)}"
           + (a.Workaround is { } w ? w ? "; has a workaround" : "; no workaround" : string.Empty)
           + (a.ByDesign ? "; by design" : string.Empty);

    private static string Why(string reason) => reason.Length > 0 ? $" ({reason})" : string.Empty;

    private static string Short(string? s)
        => DesktopReviewSettle.Text(s?.ReplaceLineEndings(" "), MaxReasonChars) ?? string.Empty;
}
