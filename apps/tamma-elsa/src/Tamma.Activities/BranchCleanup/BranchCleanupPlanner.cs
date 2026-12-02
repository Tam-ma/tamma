using Tamma.Activities.LlmCall.Models;
using Tamma.Core.Git;

namespace Tamma.Activities.BranchCleanup;

/// <summary>One branch and what the rules decided for it.</summary>
public sealed record PlannedBranch(string Name, BranchCleanupDecision Decision);

/// <summary>
/// Turns the API's branch scan plus the running-flow check into one decision per branch,
/// using <see cref="BranchCleanupPolicy"/>. Pure.
/// </summary>
public static class BranchCleanupPlanner
{
    /// <param name="runningFlows">Null when the running-flow check could not be made; every
    /// branch is then treated as in use (kept).</param>
    public static IReadOnlyList<PlannedBranch> Plan(
        string repository,
        IEnumerable<GitCleanupBranchDto> scanned,
        RunningFlowBranches? runningFlows,
        DateTimeOffset now)
    {
        var plan = new List<PlannedBranch>();
        foreach (var b in scanned)
        {
            var facts = ToFacts(b, runningFlows is null ? null : runningFlows.Uses(repository, b.Name));
            plan.Add(new PlannedBranch(b.Name, BranchCleanupPolicy.Decide(facts, now)));
        }
        return plan;
    }

    public static BranchCleanupFacts ToFacts(GitCleanupBranchDto b, bool? inUse)
    {
        var complete = b.FactsComplete;
        var prs = new List<BranchCleanupPr>();
        foreach (var pr in b.PullRequests ?? [])
        {
            BranchCleanupPrState? state = pr.State?.Trim().ToLowerInvariant() switch
            {
                "open" => BranchCleanupPrState.Open,
                "closed" => BranchCleanupPrState.Closed,
                "merged" => BranchCleanupPrState.Merged,
                _ => null,
            };
            if (state is null)
            {
                complete = false;
                continue;
            }
            prs.Add(new BranchCleanupPr(state.Value, AsUtc(pr.ClosedAt)));
        }

        return new BranchCleanupFacts(
            Name: b.Name,
            IsProtected: b.Protected,
            IsDefault: b.IsDefault,
            FactsComplete: complete,
            CommitAuthors: b.CommitAuthors ?? [],
            PullRequests: prs,
            LastCommitAt: AsUtc(b.LastCommitAt),
            InUseByRunningFlow: inUse);
    }

    private static DateTimeOffset? AsUtc(DateTime? value)
        => value is { } v ? new DateTimeOffset(DateTime.SpecifyKind(v, DateTimeKind.Utc)) : null;
}
