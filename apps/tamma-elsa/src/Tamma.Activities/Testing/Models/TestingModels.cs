using System.Text.Json.Serialization;

namespace Tamma.Activities.Testing.Models;

// ============================================
// CI Trigger & Results
// ============================================

/// <summary>
/// Result of triggering a CI pipeline run.
/// </summary>
public class CITriggerResult
{
    public bool Success { get; set; }
    public string RunId { get; set; } = string.Empty;
    public string PipelineUrl { get; set; } = string.Empty;
    public string? Error { get; set; }
    public DateTime TriggeredAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Epic 31 P3 (plan §4.3) — the typed SAFETY-NET outcome: true ONLY when
    /// the mediation plane answered the exact <c>capability_unsupported</c>
    /// failure code (the resolved platform cannot dispatch CI at all). The
    /// workflows route this to the SAME alternative step as the §4 check step
    /// (CI.WORKFLOW_DISPATCH.SKIPPED → human merge-approval path) — never
    /// into the debug-retry loop, and never as a plain error.
    /// </summary>
    public bool Unsupported { get; set; }
}

/// <summary>
/// Full CI results received when the pipeline completes (via bookmark resume).
/// </summary>
public class CIResultsPayload
{
    public string RunId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty; // Success, Failed, Cancelled
    public bool BuildPassed { get; set; }
    public int TotalTests { get; set; }
    public int PassedTests { get; set; }
    public int FailedTests { get; set; }
    public int SkippedTests { get; set; }
    // Coverage, lint and security are null when CI did not report them. A missing number
    // is "not reported", never 0: the gate judges only the numbers CI actually reported.
    public double? CoveragePercentage { get; set; }
    public int? LintWarnings { get; set; }
    public int? LintErrors { get; set; }
    public List<SecurityVulnerability>? SecurityIssues { get; set; }
    public List<FailedTestDetail> FailedTestDetails { get; set; } = new();
    public DateTime CompletedAt { get; set; }
    public TimeSpan Duration { get; set; }
    public string? ArtifactUrl { get; set; }

    /// <summary>The commit the CI run ran on, when the platform reports it. The debugging
    /// workflow checks it is the fix commit.</summary>
    public string? HeadSha { get; set; }
}

/// <summary>
/// Detail of a failed test case.
/// </summary>
public class FailedTestDetail
{
    public string TestName { get; set; } = string.Empty;
    public string? TestSuite { get; set; }
    public string ErrorMessage { get; set; } = string.Empty;
    public string? StackTrace { get; set; }
    public TimeSpan Duration { get; set; }
}

/// <summary>
/// Security vulnerability found during scanning.
/// </summary>
public class SecurityVulnerability
{
    public string Id { get; set; } = string.Empty;
    public SecuritySeverity Severity { get; set; }
    public string Package { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string? FixVersion { get; set; }
    public string? CveId { get; set; }
}

/// <summary>
/// Severity levels for security vulnerabilities.
/// </summary>
public enum SecuritySeverity
{
    Info,
    Low,
    Medium,
    High,
    Critical
}

// ============================================
// Quality Gate Evaluation
// ============================================

/// <summary>
/// Result from evaluating all CI results against quality thresholds.
/// </summary>
public class QualityGateResult
{
    public EvaluationOutcome Outcome { get; set; }
    public double OverallScore { get; set; }
    public double CoverageScore { get; set; }
    public double LintScore { get; set; }
    public double SecurityScore { get; set; }
    public double BuildScore { get; set; }
    public List<QualityIssue> Issues { get; set; } = new();
    public string Summary { get; set; } = string.Empty;
    public bool AutoFixable { get; set; }
    public int SkillLevel { get; set; }
    public QualityThresholds AppliedThresholds { get; set; } = new();

    /// <summary>The quality numbers CI did not report (coverage, lint, security); their scores are -1.</summary>
    public List<string> NotReported { get; set; } = new();
}

/// <summary>
/// Evaluation outcome for routing in the flowchart.
/// </summary>
public enum EvaluationOutcome
{
    AllPass,
    MinorIssues,
    MajorIssues,
    Critical
}

/// <summary>
/// Individual quality issue found during evaluation.
/// </summary>
public class QualityIssue
{
    public QualityIssueCategory Category { get; set; }
    public QualityIssueSeverity Severity { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? Details { get; set; }
    public string? FilePath { get; set; }
    public int? LineNumber { get; set; }
    public bool AutoFixable { get; set; }
}

/// <summary>
/// Categories for quality issues.
/// </summary>
public enum QualityIssueCategory
{
    Coverage,
    Lint,
    Security,
    Build,
    Test
}

/// <summary>
/// Severity for quality issues.
/// </summary>
public enum QualityIssueSeverity
{
    Info,
    Warning,
    Error,
    Critical
}

// ============================================
// Quality Thresholds (skill-level-aware)
// ============================================

/// <summary>
/// Quality thresholds that vary by skill level.
/// Level 1 = 60% coverage / 10 lint, Level 5 = 90% coverage / 0 lint.
/// </summary>
public class QualityThresholds
{
    public int SkillLevel { get; set; }
    public double MinCoveragePercent { get; set; }
    public int MaxLintWarnings { get; set; }
    public int MaxLintErrors { get; set; }
    public int MaxSecurityHigh { get; set; }
    public int MaxSecurityCritical { get; set; }
    public bool RequireBuildPass { get; set; } = true;
    public bool RequireAllTestsPass { get; set; } = true;

    /// <summary>
    /// Generate thresholds based on skill level (1-5).
    /// Level 1 is most lenient, Level 5 is strictest.
    /// </summary>
    public static QualityThresholds ForSkillLevel(int skillLevel)
    {
        var level = Math.Clamp(skillLevel, 1, 5);
        return new QualityThresholds
        {
            SkillLevel = level,
            // Level 1=60%, Level 2=67.5%, Level 3=75%, Level 4=82.5%, Level 5=90%
            MinCoveragePercent = 60 + (level - 1) * 7.5,
            // Level 1=10, Level 2=7, Level 3=5, Level 4=2, Level 5=0
            MaxLintWarnings = Math.Max(0, 10 - (level - 1) * 3 + (level == 5 ? -1 : 0)),
            // All levels: 0 lint errors
            MaxLintErrors = 0,
            // Level 1=2, Level 2=1, Level 3=0, Level 4=0, Level 5=0
            MaxSecurityHigh = Math.Max(0, 2 - (level - 1)),
            // All levels: 0 critical security issues
            MaxSecurityCritical = 0,
            RequireBuildPass = true,
            RequireAllTestsPass = true
        };
    }

    /// <summary>
    /// Tighten thresholds by one notch (for progressive quality).
    /// </summary>
    public QualityThresholds Tighten()
    {
        return new QualityThresholds
        {
            SkillLevel = SkillLevel,
            MinCoveragePercent = Math.Min(95, MinCoveragePercent + 5),
            MaxLintWarnings = Math.Max(0, MaxLintWarnings - 1),
            MaxLintErrors = 0,
            MaxSecurityHigh = Math.Max(0, MaxSecurityHigh - 1),
            MaxSecurityCritical = 0,
            RequireBuildPass = true,
            RequireAllTestsPass = true
        };
    }
}

/// <summary>
/// The gate's weighted score (coverage 40%, lint 25%, security 25%, build 10%) over the parts
/// CI actually reported. A part that was not reported is left out and the weights of the rest
/// are scaled up, so a missing number never counts as 0.
/// </summary>
public static class QualityScore
{
    public const double CoverageWeight = 0.40;
    public const double LintWeight = 0.25;
    public const double SecurityWeight = 0.25;
    public const double BuildWeight = 0.10;

    public static double Weighted(double? coverage, double? lint, double? security, double build)
    {
        var sum = build * BuildWeight;
        var weight = BuildWeight;
        if (coverage is { } c) { sum += c * CoverageWeight; weight += CoverageWeight; }
        if (lint is { } l) { sum += l * LintWeight; weight += LintWeight; }
        if (security is { } s) { sum += s * SecurityWeight; weight += SecurityWeight; }
        return sum / weight;
    }

    /// <summary>
    /// The lint score (0-100) over the counts CI reported, or null when it reported neither. A
    /// count CI did not report adds nothing and lends no allowance to the other.
    /// </summary>
    public static double? Lint(int? errors, int? warnings, int maxErrors, int maxWarnings)
    {
        if (errors is null && warnings is null) return null;
        var total = (errors ?? 0) + (warnings ?? 0);
        var allowed = (errors is null ? 0 : maxErrors) + (warnings is null ? 0 : maxWarnings);
        if (total == 0) return 100;
        return total <= allowed ? 100 : Math.Max(0, 100 - (total - allowed) * 10);
    }

    /// <summary>The names of the quality numbers CI did not report (coverage, lint, security).</summary>
    public static IReadOnlyList<string> NotReported(CIResultsPayload ci)
    {
        var missing = new List<string>();
        if (ci.CoveragePercentage is null) missing.Add("coverage");
        if (ci.LintWarnings is null && ci.LintErrors is null) missing.Add("lint");
        if (ci.SecurityIssues is null) missing.Add("security");
        return missing;
    }
}

// ============================================
// Coverage, Lint, Security Check Outputs
// ============================================

/// <summary>
/// Output from coverage check activity.
/// </summary>
public class CoverageCheckResult
{
    public bool Passed { get; set; }
    /// <summary>False when CI did not report coverage: the check then neither passes nor fails the gate.</summary>
    public bool Reported { get; set; } = true;
    public double? ActualCoverage { get; set; }
    public double RequiredCoverage { get; set; }
    public double Gap { get; set; }
    public List<string> UncoveredFiles { get; set; } = new();
    public string Message { get; set; } = string.Empty;
}

/// <summary>
/// Output from linting check activity.
/// </summary>
public class LintCheckResult
{
    public bool Passed { get; set; }
    /// <summary>False when CI did not report lint counts: the check then neither passes nor fails the gate.</summary>
    public bool Reported { get; set; } = true;
    public int WarningCount { get; set; }
    public int ErrorCount { get; set; }
    public int MaxWarnings { get; set; }
    public int MaxErrors { get; set; }
    public List<QualityIssue> Issues { get; set; } = new();
    public string Message { get; set; } = string.Empty;
}

/// <summary>
/// Output from security check activity.
/// </summary>
public class SecurityCheckResult
{
    public bool Passed { get; set; }
    /// <summary>False when CI did not report a security scan: the check then neither passes nor fails the gate.</summary>
    public bool Reported { get; set; } = true;
    public int CriticalCount { get; set; }
    public int HighCount { get; set; }
    public int MediumCount { get; set; }
    public int LowCount { get; set; }
    public List<SecurityVulnerability> Vulnerabilities { get; set; } = new();
    public string Message { get; set; } = string.Empty;
}

// ============================================
// Quality Report
// ============================================

/// <summary>
/// Comprehensive quality report generated after all checks.
/// Scoring weights: Coverage 40%, Lint 25%, Security 25%, Build 10%.
/// </summary>
public class QualityReport
{
    public Guid SessionId { get; set; }
    public string RunId { get; set; } = string.Empty;
    public DateTime GeneratedAt { get; set; } = DateTime.UtcNow;
    public double OverallScore { get; set; }
    public string Grade { get; set; } = string.Empty; // A, B, C, D, F
    public bool Passed { get; set; }
    public int SkillLevel { get; set; }
    public QualityThresholds AppliedThresholds { get; set; } = new();
    public CoverageCheckResult Coverage { get; set; } = new();
    public LintCheckResult Linting { get; set; } = new();
    public SecurityCheckResult Security { get; set; } = new();
    public bool BuildPassed { get; set; }
    public bool AllTestsPassed { get; set; }
    public int TotalTests { get; set; }
    public int PassedTests { get; set; }
    public int FailedTests { get; set; }
    public List<QualityIssue> AllIssues { get; set; } = new();
    public List<string> Recommendations { get; set; } = new();
    public string TeachingFeedback { get; set; } = string.Empty;
    public int ConsecutivePassCount { get; set; }
    public bool ThresholdsTightened { get; set; }

    /// <summary>The quality numbers CI did not report (coverage, lint, security). They did not affect Passed.</summary>
    public List<string> NotReported { get; set; } = new();
}

// ============================================
// Bookmark Payloads
// ============================================

/// <summary>
/// Bookmark payload for WaitForCIResults activity.
/// The bookmark ID follows the pattern: ci-result-{sessionId}-{runId}
///
/// <para><b>Epic 31 P3 (DG-5).</b> The payload now also carries the
/// <see cref="Repository"/> (<c>owner/repo</c>) and the ambient
/// <see cref="TenantId"/>, so the CI completion poller can resolve the
/// tenant's platform driver and poll THIS run's status without any
/// out-of-band state. In-flight bookmarks serialized before this change
/// simply deserialize with an empty repository — the poller skips them
/// (they end via the timeout edge exactly as before; rollout-safe).</para>
/// </summary>
public class CIResultBookmarkPayload
{
    [JsonConstructor]
    public CIResultBookmarkPayload() { }

    public CIResultBookmarkPayload(Guid sessionId, string runId, string? repository = null, string? tenantId = null)
    {
        SessionId = sessionId;
        RunId = runId;
        BookmarkId = $"ci-result-{sessionId}-{runId}";
        Repository = repository ?? string.Empty;
        TenantId = tenantId;
    }

    public Guid SessionId { get; set; }
    public string RunId { get; set; } = string.Empty;
    public string BookmarkId { get; set; } = string.Empty;

    /// <summary>The <c>owner/repo</c> full name the run belongs to (poller scope).</summary>
    public string Repository { get; set; } = string.Empty;

    /// <summary>The acting tenant (Guid string) or null in single-user/platform scope.</summary>
    public string? TenantId { get; set; }
}
