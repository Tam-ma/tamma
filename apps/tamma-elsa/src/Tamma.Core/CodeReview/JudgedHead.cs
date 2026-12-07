namespace Tamma.Core.CodeReview;

/// <summary>
/// Is the pull request still at the commit the security scan and the review panel judged?
/// Checked when the merge gate opens and again by the API right before the merge. A head
/// nobody scanned or reviewed is never merged on the strength of an older result.
/// </summary>
public static class JudgedHead
{
    /// <summary>The branch is at the judged commit.</summary>
    public const string Current = "current";

    /// <summary>The branch moved after the scan or the review, or they judged different commits.</summary>
    public const string Moved = "moved";

    /// <summary>The branch head could not be read. Not treated as current.</summary>
    public const string Unknown = "unknown";

    /// <summary>
    /// Neither the scan nor the panel produced a result for a commit (the scan was
    /// unavailable and the platform has no review mode). There is nothing to go stale; the
    /// person at the merge gate is the only judge, as recorded.
    /// </summary>
    public const string NothingJudged = "nothing_judged";

    /// <summary>The failure code of a merge refused because the head moved.</summary>
    public const string HeadMovedCode = "HEAD_MOVED";

    /// <summary>A panel whose members reviewed different commits: no single commit was judged.</summary>
    public const string Mixed = "mixed";

    public sealed record Result(string Status, string? JudgedSha, string Detail);

    /// <summary>The one commit a panel judged: null when no member names one, <see cref="Mixed"/> when they differ.</summary>
    public static string? CommonCommit(IEnumerable<string?> commits)
    {
        var distinct = commits.Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c!.Trim().ToLowerInvariant()).Distinct().ToList();
        return distinct.Count switch { 0 => null, 1 => distinct[0], _ => Mixed };
    }

    public static Result Compare(IEnumerable<string?> judgedShas, string? currentHead)
    {
        var judged = judgedShas.Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.Trim().ToLowerInvariant()).Distinct().ToList();
        if (judged.Count == 0)
            return new Result(NothingJudged, null, "no scan or review result names a commit");
        if (judged.Count > 1 || judged[0] == Mixed)
            return new Result(Moved, null, "the security scan and the reviews judged different commits, so the branch moved while they ran");
        if (string.IsNullOrWhiteSpace(currentHead))
            return new Result(Unknown, judged[0], "the head of the branch could not be read");
        var head = currentHead.Trim().ToLowerInvariant();
        return head == judged[0]
            ? new Result(Current, judged[0], $"the branch is at the judged commit {Short(judged[0])}")
            : new Result(Moved, judged[0],
                $"the scan and review judged commit {Short(judged[0])}, but the branch is now at {Short(head)}");
    }

    /// <summary>True when the judged and current heads are the same commit.</summary>
    public static bool Same(string? judgedSha, string? currentHead)
        => !string.IsNullOrWhiteSpace(judgedSha) && !string.IsNullOrWhiteSpace(currentHead)
           && string.Equals(judgedSha.Trim(), currentHead.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string Short(string sha) => sha.Length > 12 ? sha[..12] : sha;
}
