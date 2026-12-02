namespace Tamma.Platforms.Abstractions.Models;

/// <summary>
/// Epic 31 P3 (seam 5) — input for
/// <see cref="IGitPlatformClient.ListIssuesAsync"/>: the work-item
/// selection read the autonomous loop's <c>/api/engine/issues</c>
/// callback rides on. Drivers exclude pull requests from the result
/// (platforms that model PRs as issues filter them out).
/// </summary>
/// <param name="Owner">Repo owner.</param>
/// <param name="RepoName">Repo name.</param>
/// <param name="State">"open" | "closed" | "all" (platform-native filter).</param>
/// <param name="Labels">Label names the issues must ALL carry; null/empty = no filter.</param>
/// <param name="PerPage">Page size (drivers clamp to platform limits).</param>
/// <param name="Page">1-based page.</param>
public sealed record ListIssuesRequest(
    string Owner,
    string RepoName,
    string State = "open",
    IReadOnlyList<string>? Labels = null,
    int PerPage = 30,
    int Page = 1);

/// <summary>
/// Epic 31 P3 (seam 5) — input for
/// <see cref="IGitPlatformClient.CreateIssueAsync"/> (the triage /
/// issue-creation flow's engine callback). Drivers that cannot apply
/// labels/assignees at creation time apply them best-effort and never
/// fail the create for it.
/// <para><see cref="ParentNumber"/> and <see cref="BlockedBy"/> link a child issue
/// to the issue it was split from and to the issues it must wait for. Drivers write
/// them as plain issue references in the body (<see cref="IssueLinks.BodyFor"/>), which
/// every platform links.</para>
/// </summary>
public sealed record CreateIssueRequest(
    string Owner,
    string RepoName,
    string Title,
    string? Body = null,
    IReadOnlyList<string>? Labels = null,
    IReadOnlyList<string>? Assignees = null,
    string? ParentNumber = null,
    IReadOnlyList<string>? BlockedBy = null);

/// <summary>Writes the parent and blocked-by links of a new issue into its body.</summary>
public static class IssueLinks
{
    /// <summary>
    /// The body with a links footer: <c>Part of #12</c> and <c>Blocked by #13, #14</c>.
    /// The body is returned unchanged when the request has no links.
    /// </summary>
    public static string? BodyFor(CreateIssueRequest request)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.ParentNumber))
            lines.Add($"Part of #{request.ParentNumber!.Trim().TrimStart('#')}");
        var blockers = (request.BlockedBy ?? Array.Empty<string>())
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .Select(b => "#" + b.Trim().TrimStart('#'))
            .Distinct()
            .ToList();
        if (blockers.Count > 0)
            lines.Add("Blocked by " + string.Join(", ", blockers));
        if (lines.Count == 0) return request.Body;

        var body = string.IsNullOrWhiteSpace(request.Body) ? "" : request.Body!.TrimEnd() + "\n\n---\n";
        return body + string.Join("\n", lines);
    }
}

/// <summary>
/// Epic 31 P3 (seam 5) — result of
/// <see cref="IGitPlatformClient.ListSecurityAlertsAsync"/>. Alert
/// payloads are platform-native raw JSON texts (one per alert) — the
/// abstraction does not normalize security-alert schemas across
/// platforms; callers project what they need. Platforms without a
/// security-alert surface answer the typed
/// <c>capability_unsupported</c> refusal instead.
/// </summary>
/// <param name="DependabotJson">Dependency-vulnerability alerts (raw JSON per alert).</param>
/// <param name="CodeScanningJson">Static-analysis alerts (raw JSON per alert).</param>
public sealed record SecurityAlerts(
    IReadOnlyList<string> DependabotJson,
    IReadOnlyList<string> CodeScanningJson);
