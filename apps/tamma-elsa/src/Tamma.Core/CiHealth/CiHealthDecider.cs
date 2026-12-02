namespace Tamma.Core.CiHealth;

/// <summary>A finished CI run on a repository's default branch.</summary>
public sealed record CiRunCompleted(
    string Repository,
    string RunId,
    int Attempt,
    string HeadSha,
    string Conclusion,
    string? RunUrl,
    string? Workflow = null);

/// <summary>What ci-health does about a failed run.</summary>
public enum CiFailureAction
{
    /// <summary>Nothing: this step already happened for this run or commit.</summary>
    Ignore,

    /// <summary>First failure: rerun the failed jobs once (unless a person is on it).</summary>
    Rerun,

    /// <summary>Failed again after Tamma's rerun: main is broken (unless a person is on it).</summary>
    Broken,

    /// <summary>A person reran it: stand down.</summary>
    StandDown,
}

/// <summary>The ci-health rules for one finished run, with no I/O.</summary>
public static class CiHealthDecider
{
    public static bool IsSuccess(string? conclusion) =>
        string.Equals(conclusion, "success", StringComparison.OrdinalIgnoreCase);

    /// <summary>A real failure. Cancelled, skipped and neutral runs are not failures.</summary>
    public static bool IsFailure(string? conclusion) =>
        conclusion?.ToLowerInvariant() is "failure" or "timed_out" or "startup_failure";

    /// <summary>
    /// The action for a failed run. One rerun per failure, one diagnosis per failing
    /// commit. A rerun Tamma did not ask for means a person is on it.
    /// </summary>
    public static CiFailureAction OnFailure(CiRunCompleted run, CiHealthLedger ledger)
    {
        if (ledger.HasRerun(run.RunId))
        {
            return run.Attempt == 2 && !ledger.HasStoodDown(run.RunId) && !ledger.IsBrokenHandled(run.HeadSha, run.Workflow)
                ? CiFailureAction.Broken
                : CiFailureAction.Ignore;
        }

        if (run.Attempt > 1)
            return ledger.HasStoodDown(run.RunId) ? CiFailureAction.Ignore : CiFailureAction.StandDown;

        return CiFailureAction.Rerun;
    }

    /// <summary>
    /// The jobs to record as flaky for a passed run: the jobs that failed before Tamma's
    /// rerun, when this pass is that rerun and they are not recorded yet.
    /// </summary>
    public static IReadOnlyList<string> FlakesFor(CiRunCompleted run, CiHealthLedger ledger)
    {
        if (run.Attempt != 2 || !ledger.HasRerun(run.RunId) || ledger.HasFlakesFor(run.RunId)) return [];
        return ledger.RerunJobs(run.RunId);
    }
}
