namespace Tamma.Core.CiHealth;

/// <summary>
/// ci-health audit events. They are also the ci-health ledger: the flake record, the
/// per-repo <c>main_red</c> flag and the "done once" marks are all read back from these
/// events (see <see cref="CiHealthLedger"/>). Every event carries the repository in
/// <c>Tags.repository</c>.
/// </summary>
public static class CiHealthEvents
{
    /// <summary>Prefix shared by every ci-health event (the ledger reads by it).</summary>
    public static readonly string Prefix = "CI.HEALTH.";

    /// <summary>A run on the default branch failed and Tamma asked for one rerun of its failed jobs.</summary>
    public const string RerunRequested = "CI.HEALTH.RERUN.REQUESTED";

    /// <summary>The rerun passed: one flake recorded per job that failed.</summary>
    public const string FlakeRecorded = "CI.HEALTH.FLAKE.RECORDED";

    /// <summary>A person is already on it (newer commit on main, a person's ci-broken issue, or a person reran it).</summary>
    public const string StoodDown = "CI.HEALTH.STOOD_DOWN";

    /// <summary>Failed twice: <c>main_red</c> is set for the repo and the diagnosis starts.</summary>
    public const string MainBroken = "CI.HEALTH.MAIN.BROKEN";

    /// <summary>A run on the default branch passed while main was red: <c>main_red</c> is cleared.</summary>
    public const string MainRecovered = "CI.HEALTH.MAIN.RECOVERED";

    /// <summary>A job flaked 3 times in 14 days: the quarantine flow started (once per job, ever).</summary>
    public const string QuarantineStarted = "CI.HEALTH.QUARANTINE.STARTED";

    /// <summary>The ci-health workflow filed an issue (<c>Data.kind</c> = <c>ci-broken</c> or <c>flaky</c>).</summary>
    public const string IssueFiled = "CI.HEALTH.ISSUE.FILED";

    /// <summary>The ci-health workflow opened a revert pull request. A person merges it.</summary>
    public const string RevertProposed = "CI.HEALTH.REVERT.PROPOSED";

    /// <summary>The ci-health workflow opened a quarantine pull request. A person merges it.</summary>
    public const string TestQuarantined = "CI.HEALTH.TEST.QUARANTINED";

    /// <summary>The diagnosis finished (cause, culprit, summary).</summary>
    public const string Diagnosed = "CI.HEALTH.DIAGNOSED";

    /// <summary>A ci-health step failed; the detail says which.</summary>
    public const string Failed = "CI.HEALTH.FAILED";

    /// <summary>
    /// The ledger key of a repository, stamped on every ci-health event as
    /// <c>Tags.correlationId</c> so one repo's ledger is read by an indexed lookup.
    /// </summary>
    public static string LedgerKey(string repository) => "ci-health:" + repository.Trim().ToLowerInvariant();

    /// <summary>Issue kinds recorded on <see cref="IssueFiled"/>.</summary>
    public const string KindCiBroken = "ci-broken";
    public const string KindFlaky = "flaky";
}

/// <summary>Labels ci-health puts on issues and pull requests.</summary>
public static class CiHealthLabels
{
    public const string CiBroken = "tamma:ci-broken";
    public const string Flaky = "tamma:flaky";
    public const string Quarantine = "tamma:quarantine";

    /// <summary>The labels that make an issue ready for the ADL loop at top priority.</summary>
    public static readonly IReadOnlyList<string> Ready = ["tamma-auto", "priority-critical"];
}
