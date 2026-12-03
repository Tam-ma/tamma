using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Testing.Models;

namespace Tamma.Activities.Testing;

/// <summary>
/// ELSA activity that evaluates CI results against skill-level-aware quality thresholds.
/// Routes to one of four outcomes: AllPass, MinorIssues, MajorIssues, Critical.
/// Scoring weights: Coverage 40%, Lint 25%, Security 25%, Build 10%, over the parts CI
/// reported. CI's own conclusion (<c>BuildPassed</c>) is the baseline; coverage, lint and
/// security are judged only when CI reported them, and a missing number is "not reported",
/// never 0.
/// </summary>
[Activity(
    "Tamma.Testing",
    "Evaluate Results",
    "Evaluate CI results against quality thresholds with skill-level-aware routing",
    Kind = ActivityKind.Task
)]
[FlowNode("AllPass", "MinorIssues", "MajorIssues", "Critical")]
public class EvaluateResultsActivity : Activity
{
    private readonly ILogger<EvaluateResultsActivity>? _logger;

    /// <summary>CI results to evaluate</summary>
    [Input(Description = "CI pipeline results to evaluate")]
    public Input<CIResultsPayload> CIResults { get; set; } = default!;

    /// <summary>Junior developer's skill level (1-5)</summary>
    [Input(Description = "Junior skill level for threshold calculation", DefaultValue = 3)]
    public Input<int> SkillLevel { get; set; } = new(3);

    /// <summary>Number of consecutive passes (for progressive quality)</summary>
    [Input(Description = "Consecutive pass count for progressive threshold tightening", DefaultValue = 0)]
    public Input<int> ConsecutivePassCount { get; set; } = new(0);

    /// <summary>Evaluation result output</summary>
    [Output(Description = "Quality gate evaluation result")]
    public Output<QualityGateResult> EvaluationResult { get; set; } = default!;

    [JsonConstructor]
    public EvaluateResultsActivity()
    {
        _logger = null;
    }

    public EvaluateResultsActivity(ILogger<EvaluateResultsActivity> logger)
    {
        _logger = logger;
    }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var ciResults = CIResults.Get(context);
        var skillLevel = Math.Clamp(SkillLevel.Get(context), 1, 5);
        var consecutivePassCount = ConsecutivePassCount.Get(context);

        _logger?.LogInformation(
            "Evaluating CI results for run {RunId}, skill level {SkillLevel}, consecutive passes {ConsecutivePassCount}",
            ciResults.RunId, skillLevel, consecutivePassCount);

        // Generate thresholds based on skill level
        var thresholds = QualityThresholds.ForSkillLevel(skillLevel);

        // Progressive quality: tighten thresholds after 3+ consecutive passes
        if (consecutivePassCount >= 3)
        {
            thresholds = thresholds.Tighten();
            _logger?.LogInformation(
                "Tightened thresholds after {Count} consecutive passes: coverage={Coverage}%, lint warnings={LintWarnings}",
                consecutivePassCount, thresholds.MinCoveragePercent, thresholds.MaxLintWarnings);
        }

        var issues = new List<QualityIssue>();

        // Evaluate build
        var buildScore = EvaluateBuild(ciResults, thresholds, issues);

        // Evaluate tests
        EvaluateTests(ciResults, thresholds, issues);

        // Evaluate coverage
        var coverageScore = EvaluateCoverage(ciResults, thresholds, issues);

        // Evaluate linting
        var lintScore = EvaluateLinting(ciResults, thresholds, issues);

        // Evaluate security
        var securityScore = EvaluateSecurity(ciResults, thresholds, issues);

        // Weighted over the parts CI reported (QualityScore): a missing number is left out, not 0.
        var overallScore = QualityScore.Weighted(coverageScore, lintScore, securityScore, buildScore);
        var notReported = QualityScore.NotReported(ciResults);

        // Determine outcome
        var outcome = DetermineOutcome(issues, ciResults, thresholds);

        var result = new QualityGateResult
        {
            Outcome = outcome,
            OverallScore = Math.Round(overallScore, 2),
            CoverageScore = Math.Round(coverageScore ?? -1, 2),
            LintScore = Math.Round(lintScore ?? -1, 2),
            SecurityScore = Math.Round(securityScore ?? -1, 2),
            BuildScore = Math.Round(buildScore, 2),
            Issues = issues,
            Summary = GenerateSummary(outcome, overallScore, issues, notReported),
            NotReported = notReported.ToList(),
            AutoFixable = issues.Any(i => i.AutoFixable),
            SkillLevel = skillLevel,
            AppliedThresholds = thresholds
        };

        EvaluationResult.Set(context, result);

        _logger?.LogInformation(
            "Evaluation complete: Outcome={Outcome}, Score={Score}, Issues={IssueCount}, NotReported={NotReported}",
            outcome, overallScore, issues.Count, notReported.Count == 0 ? "none" : string.Join(",", notReported));

        // Route to the appropriate outcome
        var outcomeName = outcome.ToString();
        await context.CompleteActivityWithOutcomesAsync(outcomeName);
    }

    private static double EvaluateBuild(CIResultsPayload ciResults, QualityThresholds thresholds, List<QualityIssue> issues)
    {
        if (!ciResults.BuildPassed && thresholds.RequireBuildPass)
        {
            issues.Add(new QualityIssue
            {
                Category = QualityIssueCategory.Build,
                Severity = QualityIssueSeverity.Critical,
                Message = "Build failed",
                AutoFixable = false
            });
            return 0;
        }

        return ciResults.BuildPassed ? 100 : 0;
    }

    private static void EvaluateTests(CIResultsPayload ciResults, QualityThresholds thresholds, List<QualityIssue> issues)
    {
        if (ciResults.FailedTests > 0 && thresholds.RequireAllTestsPass)
        {
            issues.Add(new QualityIssue
            {
                Category = QualityIssueCategory.Test,
                Severity = ciResults.FailedTests > 5
                    ? QualityIssueSeverity.Critical
                    : QualityIssueSeverity.Error,
                Message = $"{ciResults.FailedTests} test(s) failed out of {ciResults.TotalTests}",
                AutoFixable = false
            });

            foreach (var failedTest in ciResults.FailedTestDetails)
            {
                issues.Add(new QualityIssue
                {
                    Category = QualityIssueCategory.Test,
                    Severity = QualityIssueSeverity.Error,
                    Message = $"Test failed: {failedTest.TestName}",
                    Details = failedTest.ErrorMessage,
                    AutoFixable = false
                });
            }
        }
    }

    /// <summary>The coverage score, or null when CI did not report coverage (no issue is raised).</summary>
    private static double? EvaluateCoverage(CIResultsPayload ciResults, QualityThresholds thresholds, List<QualityIssue> issues)
    {
        if (ciResults.CoveragePercentage is not { } coverage) return null;

        if (coverage < thresholds.MinCoveragePercent)
        {
            var gap = thresholds.MinCoveragePercent - coverage;
            var severity = gap > 20
                ? QualityIssueSeverity.Critical
                : gap > 10
                    ? QualityIssueSeverity.Error
                    : QualityIssueSeverity.Warning;

            issues.Add(new QualityIssue
            {
                Category = QualityIssueCategory.Coverage,
                Severity = severity,
                Message = $"Coverage {coverage:F1}% is below threshold {thresholds.MinCoveragePercent:F1}% (gap: {gap:F1}%)",
                AutoFixable = false
            });
        }

        // Score: 100 if at or above threshold, proportional below
        return coverage >= thresholds.MinCoveragePercent
            ? 100
            : Math.Max(0, (coverage / thresholds.MinCoveragePercent) * 100);
    }

    /// <summary>The lint score, or null when CI reported no lint counts. Each count is judged only when reported.</summary>
    private static double? EvaluateLinting(CIResultsPayload ciResults, QualityThresholds thresholds, List<QualityIssue> issues)
    {
        if (ciResults.LintErrors is null && ciResults.LintWarnings is null) return null;
        var lintErrors = ciResults.LintErrors ?? 0;
        var lintWarnings = ciResults.LintWarnings ?? 0;

        if (ciResults.LintErrors > thresholds.MaxLintErrors)
        {
            issues.Add(new QualityIssue
            {
                Category = QualityIssueCategory.Lint,
                Severity = QualityIssueSeverity.Error,
                Message = $"{ciResults.LintErrors} lint error(s) found (max allowed: {thresholds.MaxLintErrors})",
                AutoFixable = true
            });
        }

        if (ciResults.LintWarnings > thresholds.MaxLintWarnings)
        {
            issues.Add(new QualityIssue
            {
                Category = QualityIssueCategory.Lint,
                Severity = QualityIssueSeverity.Warning,
                Message = $"{ciResults.LintWarnings} lint warning(s) found (max allowed: {thresholds.MaxLintWarnings})",
                AutoFixable = true
            });
        }

        // Score based on total lint issues vs threshold
        var totalLintIssues = lintErrors + lintWarnings;
        var maxAllowed = (ciResults.LintErrors is null ? 0 : thresholds.MaxLintErrors)
                         + (ciResults.LintWarnings is null ? 0 : thresholds.MaxLintWarnings);

        if (totalLintIssues == 0) return 100;
        if (maxAllowed == 0) return totalLintIssues == 0 ? 100 : Math.Max(0, 100 - totalLintIssues * 10);

        return totalLintIssues <= maxAllowed
            ? 100
            : Math.Max(0, 100 - ((totalLintIssues - maxAllowed) * 10));
    }

    /// <summary>The security score, or null when CI reported no security scan (no issue is raised).</summary>
    private static double? EvaluateSecurity(CIResultsPayload ciResults, QualityThresholds thresholds, List<QualityIssue> issues)
    {
        if (ciResults.SecurityIssues is not { } findings) return null;
        var criticalCount = findings.Count(s => s.Severity == SecuritySeverity.Critical);
        var highCount = findings.Count(s => s.Severity == SecuritySeverity.High);

        if (criticalCount > thresholds.MaxSecurityCritical)
        {
            issues.Add(new QualityIssue
            {
                Category = QualityIssueCategory.Security,
                Severity = QualityIssueSeverity.Critical,
                Message = $"{criticalCount} critical security vulnerability(s) found",
                AutoFixable = false
            });
        }

        if (highCount > thresholds.MaxSecurityHigh)
        {
            issues.Add(new QualityIssue
            {
                Category = QualityIssueCategory.Security,
                Severity = QualityIssueSeverity.Error,
                Message = $"{highCount} high security vulnerability(s) found (max allowed: {thresholds.MaxSecurityHigh})",
                AutoFixable = false
            });
        }

        // Each high finding is listed. Within the level's MaxSecurityHigh allowance it is a
        // warning — otherwise the allowance would never change the routing.
        var highOverAllowance = highCount > thresholds.MaxSecurityHigh;
        foreach (var vuln in findings.Where(s =>
            s.Severity is SecuritySeverity.Critical or SecuritySeverity.High))
        {
            issues.Add(new QualityIssue
            {
                Category = QualityIssueCategory.Security,
                Severity = vuln.Severity == SecuritySeverity.Critical
                    ? QualityIssueSeverity.Critical
                    : highOverAllowance ? QualityIssueSeverity.Error : QualityIssueSeverity.Warning,
                Message = $"[{vuln.Severity}] {vuln.Package}: {vuln.Description}",
                Details = vuln.CveId,
                AutoFixable = !string.IsNullOrEmpty(vuln.FixVersion)
            });
        }

        // Score: deduct per severity
        var score = 100.0;
        score -= criticalCount * 30;
        score -= highCount * 15;
        score -= findings.Count(s => s.Severity == SecuritySeverity.Medium) * 5;

        return Math.Max(0, score);
    }

    private static EvaluationOutcome DetermineOutcome(
        List<QualityIssue> issues, CIResultsPayload ciResults, QualityThresholds thresholds)
    {
        var hasCritical = issues.Any(i => i.Severity == QualityIssueSeverity.Critical);
        var hasErrors = issues.Any(i => i.Severity == QualityIssueSeverity.Error);
        var hasWarnings = issues.Any(i => i.Severity == QualityIssueSeverity.Warning);

        if (hasCritical || (!ciResults.BuildPassed && thresholds.RequireBuildPass))
            return EvaluationOutcome.Critical;

        if (hasErrors)
            return EvaluationOutcome.MajorIssues;

        if (hasWarnings)
            return EvaluationOutcome.MinorIssues;

        return EvaluationOutcome.AllPass;
    }

    private static string GenerateSummary(EvaluationOutcome outcome, double score, List<QualityIssue> issues,
        IReadOnlyList<string> notReported)
    {
        var issueBreakdown = issues
            .GroupBy(i => i.Category)
            .Select(g => $"{g.Key}: {g.Count()} issue(s)")
            .ToList();

        var breakdown = issueBreakdown.Count > 0
            ? string.Join(", ", issueBreakdown)
            : "No issues found";
        if (notReported.Count > 0)
            breakdown += $". Not reported by CI: {string.Join(", ", notReported)}";

        return outcome switch
        {
            EvaluationOutcome.AllPass =>
                $"All quality gates passed with score {score:F0}/100. {breakdown}",
            EvaluationOutcome.MinorIssues =>
                $"Quality gates passed with minor issues (score: {score:F0}/100). {breakdown}",
            EvaluationOutcome.MajorIssues =>
                $"Quality gates failed with major issues (score: {score:F0}/100). {breakdown}",
            EvaluationOutcome.Critical =>
                $"Critical quality gate failures (score: {score:F0}/100). {breakdown}",
            _ => $"Evaluation complete (score: {score:F0}/100). {breakdown}"
        };
    }
}
