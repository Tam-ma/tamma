namespace Tamma.Activities.BranchCleanup;

/// <summary>Events the branch-cleanup flow emits. Counts only, never branch names.</summary>
public static class BranchCleanupEvents
{
    public const string Started = "BRANCH.CLEANUP.STARTED";
    public const string Completed = "BRANCH.CLEANUP.COMPLETED";
    public const string Failed = "BRANCH.CLEANUP.FAILED";
}
