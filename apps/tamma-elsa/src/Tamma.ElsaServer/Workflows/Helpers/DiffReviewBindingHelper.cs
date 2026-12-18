using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tamma.Core.Documents;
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
    /// The lifecycle's issue id — the review's resume key:
    /// <c>{repo}#pr-{n}@{sha}@diff-{16 hex}#diff-review</c>, <c>{repo}#pr-{n}@diff-{16 hex}#diff-review</c>
    /// without a commit, or <c>{repo}@{sha}@diff-{16 hex}#diff-review</c> for a commit with no pull
    /// request. It keys on the CHANGE, not the issue: one issue can have many reviews. The diff digest
    /// is in every key, because the same head commit can carry a different diff (a pull request
    /// retargeted to another base branch); a changed diff is a new review, never a re-read of the
    /// earlier verdict. The repository is read by <see cref="RepositoryName.Key"/>, so one repository
    /// written two ways is one key.
    /// </summary>
    public static string LifecycleIssueId(string? repository, int prNumber, string? commitSha, string? diff)
    {
        var repo = RepositoryName.Key(repository).TrimStart('|');
        var sha = commitSha?.Trim().ToLowerInvariant() ?? "";
        var head = sha.Length > 0 ? $"@{sha}" : "";
        var change = prNumber > 0 ? $"#pr-{prNumber}{head}" : head;
        return $"{repo}{change}@{DiffDigest(diff)}#{Scope}";
    }

    /// <summary><c>diff-</c> and the first 16 hex characters of the SHA-256 of the diff, line endings made <c>\n</c>.</summary>
    public static string DiffDigest(string? diff)
    {
        var text = (diff ?? "").Replace("\r\n", "\n");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return "diff-" + Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    /// <summary>
    /// Why an accepted review cannot be reported, or <c>""</c> when it can: the lifecycle must return a
    /// real document id, a body that is a non-empty object, and a review that still validates against
    /// the change it was asked about (<paramref name="validationContextJson"/>, so <c>SUBJECT_MISMATCH</c>
    /// applies). A missing or corrupt stored review is a failure, never an empty success.
    /// </summary>
    public static string DescribeAcceptedReviewProblem(string? documentId, string? documentJson, string validationContextJson)
    {
        if (!Guid.TryParse(documentId, out var id) || id == Guid.Empty)
            return "The accepted review has no document id; it may be missing from the document store. No verdict was reported.";
        JsonElement payload;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(documentJson) ? "null" : documentJson);
            payload = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return "The accepted review's body could not be read. No verdict was reported.";
        }
        if (payload.ValueKind != JsonValueKind.Object || !payload.EnumerateObject().Any())
            return "The accepted review's body is missing or empty. No verdict was reported.";
        // A verdict counts its issues, so the list must really be there: a missing or null "issues"
        // would otherwise read as zero issues and report an approval nobody checked.
        if (!payload.TryGetProperty("issues", out var issues) || issues.ValueKind != JsonValueKind.Array)
            return "The accepted review has no issues list. No verdict was reported.";
        var result = DocumentTypeRegistry.Resolve(DocumentTypeKey.Review).ValidateWithContext(payload, validationContextJson);
        return result.IsValid
            ? ""
            : "The accepted review does not validate (" + string.Join(", ", result.Violations.Select(v => v.Code).Distinct())
              + "). No verdict was reported.";
    }

    /// <summary>The parent the stored review envelope names; <c>""</c> when it names none or is unreadable.</summary>
    public static string ReadStoredParent(string? envelopeJson)
    {
        if (string.IsNullOrWhiteSpace(envelopeJson)) return "";
        try
        {
            using var doc = JsonDocument.Parse(envelopeJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("parentDocumentId", out var p)
                   && p.ValueKind == JsonValueKind.String
                   && Guid.TryParse(p.GetString(), out var parent) && parent != Guid.Empty
                ? parent.ToString()
                : "";
        }
        catch (JsonException)
        {
            return "";
        }
    }

    /// <summary>The queryable tags naming the change: <c>prNumber</c> (when there is one) and <c>commitSha</c> (when given).</summary>
    public static string BuildChangeTagsJson(int prNumber, string? commitSha)
    {
        var tags = new Dictionary<string, string>();
        if (prNumber > 0) tags["prNumber"] = prNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var sha = commitSha?.Trim().ToLowerInvariant() ?? "";
        if (sha.Length > 0) tags["commitSha"] = sha;
        return JsonSerializer.Serialize(tags);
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

    /// <summary>
    /// The review's lineage parent, the same for the dispatch and the report (review of #754 round 3).
    /// A fresh run uses the criteria, else the plan. A re-entry (at review, accept or complete) works
    /// on a draft stored before this run, so it keeps that draft's stored parent — revisions included.
    /// </summary>
    public static string ParentFor(string? positionStage, string? storedEnvelopeJson,
        string? acceptanceCriteriaDocumentId, string? planDocumentId)
        => !string.IsNullOrEmpty(positionStage) && positionStage != "produce"
            ? ReadStoredParent(storedEnvelopeJson)
            : ChooseParentDocumentId(acceptanceCriteriaDocumentId, planDocumentId);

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
