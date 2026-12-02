namespace Tamma.Core.Git;

/// <summary>A pull request seen for a branch. <paramref name="ClosedAt"/> is when it was
/// closed or merged (the last-update time, never earlier, when the platform gives no close time).</summary>
public sealed record BranchCleanupPr(BranchCleanupPrState State, DateTimeOffset? ClosedAt);

public enum BranchCleanupPrState
{
    Open,
    Closed,
    Merged,
}

/// <summary>
/// What branch-cleanup knows about one branch.
/// </summary>
/// <param name="Name">Branch name.</param>
/// <param name="IsProtected">The platform reports branch protection.</param>
/// <param name="IsDefault">The repo's default branch.</param>
/// <param name="FactsComplete">False when any read for this branch failed.</param>
/// <param name="CommitAuthors">Author names of the commits on this branch that are not on the
/// default branch.</param>
/// <param name="PullRequests">Every PR whose source is this branch.</param>
/// <param name="LastCommitAt">Time of the branch's newest commit.</param>
/// <param name="InUseByRunningFlow">True when a running flow uses the branch; null when that
/// could not be checked.</param>
public sealed record BranchCleanupFacts(
    string Name,
    bool IsProtected,
    bool IsDefault,
    bool FactsComplete,
    IReadOnlyList<string> CommitAuthors,
    IReadOnlyList<BranchCleanupPr> PullRequests,
    DateTimeOffset? LastCommitAt,
    bool? InUseByRunningFlow);

public enum BranchCleanupAction
{
    Keep,
    Delete,
}

public sealed record BranchCleanupDecision(BranchCleanupAction Action, string Reason)
{
    public static BranchCleanupDecision Keep(string reason) => new(BranchCleanupAction.Keep, reason);
    public static BranchCleanupDecision Delete(string reason) => new(BranchCleanupAction.Delete, reason);
}

/// <summary>
/// The fixed branch-cleanup rules. No model calls. Anything unknown keeps the branch.
/// <list type="bullet">
///   <item>Keep: not a Tamma branch, protected or default, a read failed, a human committed,
///     an open PR, a running flow uses it (or that could not be checked).</item>
///   <item>Delete: its PR merged; its PR was closed without merging more than
///     <see cref="ClosedDays"/> days ago; no PR and no commit in <see cref="StaleDays"/> days.</item>
///   <item>Otherwise keep.</item>
/// </list>
/// </summary>
public static class BranchCleanupPolicy
{
    public const int ClosedDays = 7;
    public const int StaleDays = 30;

    public static class Reasons
    {
        public const string NotTammaBranch = "not_tamma_branch";
        public const string Protected = "protected";
        public const string Unsure = "unsure";
        public const string HumanCommit = "human_commit";
        public const string OpenPr = "open_pr";
        public const string InUse = "in_use";
        public const string RecentlyClosed = "recently_closed";
        public const string RecentCommit = "recent_commit";
        public const string PrMerged = "pr_merged";
        public const string PrClosed = "pr_closed";
        public const string Stale = "stale";
    }

    public static BranchCleanupDecision Decide(BranchCleanupFacts facts, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(facts);

        if (!TammaBranchNames.IsTammaBranch(facts.Name))
            return BranchCleanupDecision.Keep(Reasons.NotTammaBranch);
        if (facts.IsProtected || facts.IsDefault)
            return BranchCleanupDecision.Keep(Reasons.Protected);
        if (!facts.FactsComplete)
            return BranchCleanupDecision.Keep(Reasons.Unsure);
        if (facts.CommitAuthors.Any(a => !IsAutomationAuthor(a)))
            return BranchCleanupDecision.Keep(Reasons.HumanCommit);
        if (facts.PullRequests.Any(p => p.State == BranchCleanupPrState.Open))
            return BranchCleanupDecision.Keep(Reasons.OpenPr);
        if (facts.InUseByRunningFlow != false)
            return BranchCleanupDecision.Keep(Reasons.InUse);

        if (facts.PullRequests.Any(p => p.State == BranchCleanupPrState.Merged))
            return BranchCleanupDecision.Delete(Reasons.PrMerged);

        if (facts.PullRequests.Count > 0)
        {
            // Every PR is closed without merging. Use the latest close.
            if (facts.PullRequests.Any(p => p.ClosedAt is null))
                return BranchCleanupDecision.Keep(Reasons.Unsure);
            var lastClosed = facts.PullRequests.Max(p => p.ClosedAt!.Value);
            return now - lastClosed > TimeSpan.FromDays(ClosedDays)
                ? BranchCleanupDecision.Delete(Reasons.PrClosed)
                : BranchCleanupDecision.Keep(Reasons.RecentlyClosed);
        }

        if (facts.LastCommitAt is not { } lastCommit)
            return BranchCleanupDecision.Keep(Reasons.Unsure);
        return now - lastCommit > TimeSpan.FromDays(StaleDays)
            ? BranchCleanupDecision.Delete(Reasons.Stale)
            : BranchCleanupDecision.Keep(Reasons.RecentCommit);
    }

    /// <summary>
    /// True when a commit author is automation (Tamma's agent commits as
    /// <c>tamma-agent[bot]</c>; commits made through a GitHub App are authored as
    /// <c>&lt;app&gt;[bot]</c>). Any other name, or an empty one, counts as a human.
    /// </summary>
    public static bool IsAutomationAuthor(string? authorName)
        => !string.IsNullOrWhiteSpace(authorName)
           && authorName.Trim().EndsWith("[bot]", StringComparison.OrdinalIgnoreCase);
}
