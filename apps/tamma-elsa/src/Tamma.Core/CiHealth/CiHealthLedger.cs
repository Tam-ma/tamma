namespace Tamma.Core.CiHealth;

/// <summary>One ci-health event as the ledger needs it.</summary>
/// <param name="Type">A <see cref="CiHealthEvents"/> type.</param>
/// <param name="At">When it was recorded (UTC).</param>
/// <param name="RunId">The CI run id, when the event is about a run.</param>
/// <param name="Sha">The commit, when the event is about one.</param>
/// <param name="Job">The job name (flake and quarantine events).</param>
/// <param name="Jobs">The failed jobs (rerun events).</param>
/// <param name="IssueNumber">The issue (issue events), else 0.</param>
/// <param name="Kind">The issue kind (issue events).</param>
/// <param name="Workflow">The CI workflow name (broken events).</param>
/// <param name="LogTail">The end of the failed job logs, kept on rerun events for a later quarantine.</param>
public sealed record CiHealthRecord(
    string Type,
    DateTime At,
    string? RunId = null,
    string? Sha = null,
    string? Job = null,
    IReadOnlyList<string>? Jobs = null,
    int IssueNumber = 0,
    string? Kind = null,
    string? LogTail = null,
    string? Workflow = null);

/// <summary>
/// The ci-health state of one repository, projected from its ci-health events. Holds the
/// per-repo <c>main_red</c> flag, the flake record and the "each step once" marks.
/// </summary>
public sealed class CiHealthLedger
{
    /// <summary>Flakes of the same job inside this window start a quarantine.</summary>
    public static readonly TimeSpan FlakeWindow = TimeSpan.FromDays(14);

    /// <summary>Flakes in <see cref="FlakeWindow"/> that start a quarantine.</summary>
    public const int FlakeThreshold = 3;

    private readonly List<CiHealthRecord> _records;

    public CiHealthLedger(IEnumerable<CiHealthRecord> records)
    {
        _records = records.OrderBy(r => r.At).ToList();
    }

    public IReadOnlyList<CiHealthRecord> Records => _records;

    private IEnumerable<CiHealthRecord> WorkflowStates =>
        _records.Where(r => r.Type is CiHealthEvents.MainBroken or CiHealthEvents.MainRecovered)
            .GroupBy(r => r.Workflow)
            .Select(g => g.Last());

    /// <summary>True while any workflow that broke has yet to recover.</summary>
    public bool IsMainRed => WorkflowStates.Any(r => r.Type == CiHealthEvents.MainBroken);

    public bool RecoversWith(string? workflow) =>
        WorkflowStates.Any(r => r.Type == CiHealthEvents.MainBroken
            && string.Equals(r.Workflow, workflow, StringComparison.Ordinal));

    /// <summary>True when Tamma already asked for the one rerun of this run.</summary>
    public bool HasRerun(string runId) => Find(CiHealthEvents.RerunRequested, runId) is not null;

    /// <summary>The jobs that failed before the rerun.</summary>
    public IReadOnlyList<string> RerunJobs(string runId) => Find(CiHealthEvents.RerunRequested, runId)?.Jobs ?? [];

    /// <summary>The log tail kept from the latest rerun where <paramref name="job"/> failed.</summary>
    public string? LastLogTailFor(string job) =>
        _records.LastOrDefault(r => r.Type == CiHealthEvents.RerunRequested
            && r.Jobs is not null && r.Jobs.Contains(job, StringComparer.Ordinal))?.LogTail;

    /// <summary>True when this run's flakes are already recorded.</summary>
    public bool HasFlakesFor(string runId) => Find(CiHealthEvents.FlakeRecorded, runId) is not null;

    /// <summary>True when this run already stood down.</summary>
    public bool HasStoodDown(string runId) => Find(CiHealthEvents.StoodDown, runId) is not null;

    /// <summary>True when this failing commit was already handled as a broken main (one diagnosis per sha).</summary>
    public bool IsBrokenHandled(string sha, string? workflow) =>
        _records.Any(r => r.Type == CiHealthEvents.MainBroken && r.Workflow == workflow
            && string.Equals(r.Sha, sha, StringComparison.OrdinalIgnoreCase));

    /// <summary>Flakes of <paramref name="job"/> recorded since <paramref name="now"/> minus the window.</summary>
    public int FlakeCount(string job, DateTime now) =>
        _records.Count(r => r.Type == CiHealthEvents.FlakeRecorded
            && string.Equals(r.Job, job, StringComparison.Ordinal)
            && r.At >= now - FlakeWindow);

    /// <summary>
    /// True when a quarantine already started for this job. One quarantine per job, ever:
    /// if a person restores the test, Tamma never quarantines it again.
    /// </summary>
    public bool WasQuarantined(string job) =>
        _records.Any(r => r.Type == CiHealthEvents.QuarantineStarted && string.Equals(r.Job, job, StringComparison.Ordinal));

    /// <summary>Should this job be quarantined now?</summary>
    public bool ShouldQuarantine(string job, DateTime now) =>
        !WasQuarantined(job) && FlakeCount(job, now) >= FlakeThreshold;

    /// <summary>Every ci-broken issue Tamma filed for this repo.</summary>
    public IReadOnlySet<int> TammaCiBrokenIssues =>
        _records.Where(r => r.Type == CiHealthEvents.IssueFiled && r.Kind == CiHealthEvents.KindCiBroken && r.IssueNumber > 0)
            .Select(r => r.IssueNumber).ToHashSet();

    /// <summary>The ci-broken issues filed for failures in the recovering workflow.</summary>
    public IReadOnlyList<int> CiBrokenIssuesFor(string? workflow)
    {
        var lastRecovered = _records.LastOrDefault(r => r.Type == CiHealthEvents.MainRecovered
            && r.Workflow == workflow)?.At ?? DateTime.MinValue;
        var brokenRuns = _records.Where(r => r.Type == CiHealthEvents.MainBroken && r.Workflow == workflow
            && r.At > lastRecovered).Select(r => r.RunId).ToHashSet();
        return _records
            .Where(r => r.Type == CiHealthEvents.IssueFiled && r.Kind == CiHealthEvents.KindCiBroken
                && r.IssueNumber > 0 && brokenRuns.Contains(r.RunId))
            .Select(r => r.IssueNumber).Distinct().ToList();
    }

    /// <summary>
    /// True when Tamma must not merge into this repo now: main is red. A merge whose issue
    /// is one of Tamma's ci-broken issues is the fix, so it is not held.
    /// </summary>
    public bool HoldsMerge(int issueNumber) =>
        IsMainRed && !(issueNumber > 0 && TammaCiBrokenIssues.Contains(issueNumber));

    private CiHealthRecord? Find(string type, string runId) =>
        _records.LastOrDefault(r => r.Type == type && string.Equals(r.RunId, runId, StringComparison.Ordinal));
}
