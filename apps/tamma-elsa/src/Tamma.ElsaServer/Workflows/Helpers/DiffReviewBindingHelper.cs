using System.Text;
using System.Text.Json;
using Tamma.Core.Git;

namespace Tamma.ElsaServer.Workflows.Helpers;

/// <summary>
/// Story 41-17A — the pure, Elsa-free core of the <c>diff-review</c> binding. Every function is total
/// and fails closed (an unreadable or missing value gives the empty value, never a throw out of a
/// routing lambda).
/// </summary>
public static class DiffReviewBindingHelper
{
    /// <summary>The producer scope on the lifecycle's issue id.</summary>
    public const string Scope = "diff-review";

    /// <summary>
    /// What the run is missing, or <c>""</c> when it can be reviewed: a repository, a pull request
    /// number or a commit, and a non-empty diff. This binding reviews the diff its caller hands it; it
    /// fetches nothing.
    /// </summary>
    public static string DescribeMissingInput(string? repository, int prNumber, string? commitSha, string? diff)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(repository))
            missing.Add("a repository");
        if (prNumber <= 0 && string.IsNullOrWhiteSpace(commitSha))
            missing.Add("a prNumber or commitSha");
        if (string.IsNullOrWhiteSpace(diff))
            missing.Add("the diff (this workflow reviews the diff it is given; it does not fetch one)");
        return missing.Count == 0 ? "" : "A diff review needs " + string.Join(", ", missing) + ". No review was written.";
    }

    /// <summary>The <c>{kind:"diff", repository, prNumber?, commitSha?}</c> subject the reviewer must echo.</summary>
    public static string BuildSubjectJson(string? repository, int prNumber, string? commitSha)
    {
        var subject = new Dictionary<string, object> { ["kind"] = "diff", ["repository"] = repository?.Trim() ?? "" };
        if (prNumber > 0) subject["prNumber"] = prNumber;
        var sha = commitSha?.Trim() ?? "";
        if (sha.Length > 0) subject["commitSha"] = sha;
        return JsonSerializer.Serialize(subject);
    }

    /// <summary>The validation context that turns on <c>SUBJECT_MISMATCH</c> for this subject.</summary>
    public static string BuildValidationContext(string? repository, int prNumber, string? commitSha)
        => $$"""{"expectedSubject":{{BuildSubjectJson(repository, prNumber, commitSha)}}}""";

    /// <summary>
    /// The lifecycle's issue id — the review's resume key: <c>{repo}#pr-{n}[@{sha}]#diff-review</c>, or
    /// <c>{repo}@{sha}#diff-review</c> for a commit with no pull request. It keys on the CHANGE, not the
    /// issue: one issue can have many reviews, and a new push (a new head commit) is a new review
    /// rather than a re-entry into the last one. The repository is read by
    /// <see cref="RepositoryName.Key"/>, so one repository written two ways is one key.
    /// </summary>
    public static string LifecycleIssueId(string? repository, int prNumber, string? commitSha)
    {
        var repo = RepositoryName.Key(repository).TrimStart('|');
        var sha = commitSha?.Trim().ToLowerInvariant() ?? "";
        var change = prNumber > 0
            ? sha.Length > 0 ? $"#pr-{prNumber}@{sha}" : $"#pr-{prNumber}"
            : $"@{sha}";
        return $"{repo}{change}#{Scope}";
    }

    /// <summary>
    /// The DECLARED <c>contextDocuments</c> value: the accepted acceptance criteria and plan, each under
    /// a labelled heading. Neither present ⇒ <c>""</c>.
    /// </summary>
    public static string BuildContext(string? acceptanceCriteriaJson, string? planJson)
    {
        var criteria = Normalize(acceptanceCriteriaJson);
        var plan = Normalize(planJson);
        var sb = new StringBuilder();
        if (criteria.Length > 0)
            sb.Append("## Accepted Acceptance Criteria\n").Append(criteria);
        if (plan.Length > 0)
        {
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append("## Accepted Plan\n").Append(plan);
        }
        return sb.ToString();
    }

    /// <summary>Single-parent lineage: the accepted acceptance criteria, else the plan, else <c>""</c>.</summary>
    public static string ChooseParentDocumentId(string? acceptanceCriteriaDocumentId, string? planDocumentId)
    {
        var criteria = acceptanceCriteriaDocumentId?.Trim() ?? "";
        return criteria.Length > 0 ? criteria : planDocumentId?.Trim() ?? "";
    }

    /// <summary>
    /// Why the context could not be read, or <c>""</c> when both reads worked (an absent document is not
    /// a failure). A review written after a failed read would judge the change against nothing it was
    /// meant to meet and name the wrong parent, so the binding ends failed instead.
    /// </summary>
    public static string DescribeReadFailure(
        bool criteriaReadFailed, string? criteriaReadError, bool planReadFailed, string? planReadError)
    {
        var reasons = new List<string>();
        if (criteriaReadFailed)
            reasons.Add($"The accepted acceptance criteria could not be read ({Why(criteriaReadError)}).");
        if (planReadFailed)
            reasons.Add($"The accepted plan could not be read ({Why(planReadError)}).");
        return reasons.Count == 0 ? "" : string.Join(" ", reasons) + " No review was written.";
    }

    /// <summary>The accepted review's decision and issue counts; empty and zero when unreadable.</summary>
    public static (string Decision, int IssueCount, int BlockingCount) ReadVerdict(string? documentJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(ProjectReview(documentJson));
            var root = doc.RootElement;
            var decision = root.TryGetProperty("decision", out var d) && d.ValueKind == JsonValueKind.String
                ? d.GetString() ?? ""
                : "";
            if (!root.TryGetProperty("issues", out var issues) || issues.ValueKind != JsonValueKind.Array)
                return (decision, 0, 0);
            var blocking = issues.EnumerateArray().Count(i =>
                i.ValueKind == JsonValueKind.Object &&
                i.TryGetProperty("severity", out var s) && s.ValueKind == JsonValueKind.String &&
                s.GetString() == "critical");
            return (decision, issues.GetArrayLength(), blocking);
        }
        catch (JsonException)
        {
            return ("", 0, 0);
        }
    }

    /// <summary>The <c>DIFF_REVIEW.RUN.VERDICT</c> data: the decision, the counts and the change reviewed.</summary>
    public static string BuildVerdictDataJson(
        (string Decision, int IssueCount, int BlockingCount) verdict, int prNumber, string? commitSha)
    {
        var data = new Dictionary<string, object>
        {
            ["decision"] = verdict.Decision,
            ["issueCount"] = verdict.IssueCount,
            ["blockingCount"] = verdict.BlockingCount,
        };
        if (prNumber > 0) data["prNumber"] = prNumber;
        var sha = commitSha?.Trim() ?? "";
        if (sha.Length > 0) data["commitSha"] = sha;
        return JsonSerializer.Serialize(data);
    }

    /// <summary>The accepted review as a JSON object's raw text; <c>"{}"</c> when unreadable.</summary>
    public static string ProjectReview(string? documentJson)
    {
        if (string.IsNullOrWhiteSpace(documentJson))
            return "{}";
        try
        {
            using var doc = JsonDocument.Parse(documentJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.GetRawText() : "{}";
        }
        catch (JsonException)
        {
            return "{}";
        }
    }

    private static string Normalize(string? json)
    {
        var trimmed = json?.Trim() ?? "";
        return trimmed is "" or "{}" or "[]" or "null" ? "" : trimmed;
    }

    private static string Why(string? error)
        => string.IsNullOrWhiteSpace(error) ? "unknown read error" : error.Trim();
}
