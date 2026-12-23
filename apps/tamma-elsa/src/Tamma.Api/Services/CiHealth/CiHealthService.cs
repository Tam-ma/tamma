using System.Text.Json;
using Tamma.Core.CiHealth;
using Tamma.Core.Logging;
using Tamma.Platforms.Abstractions;
using Tamma.Platforms.Abstractions.Models;

namespace Tamma.Api.Services.CiHealth;

/// <summary>Starts the <c>ci-health</c> workflow (the diagnosis, revert and quarantine steps).</summary>
public interface ICiHealthWorkflowStarter
{
    Task StartAsync(Dictionary<string, object> input, CancellationToken ct = default);
}

/// <summary>Starts <c>ci-health</c> through the Elsa API.</summary>
public sealed class ElsaCiHealthWorkflowStarter : ICiHealthWorkflowStarter
{
    public const string DefinitionId = "ci-health";

    private readonly IElsaWorkflowService _elsa;

    public ElsaCiHealthWorkflowStarter(IElsaWorkflowService elsa) => _elsa = elsa;

    public Task StartAsync(Dictionary<string, object> input, CancellationToken ct = default)
        => _elsa.StartWorkflowAsync(DefinitionId, input);
}

/// <summary>
/// The ci-health detector. Called for every finished CI run on a repository's default
/// branch. It does the cheap, rule-based part itself and starts the <c>ci-health</c>
/// workflow for the parts that need a model or an agent:
/// <list type="bullet">
///   <item>A repository Tamma has not run an agent on: nothing.</item>
///   <item>First failure: stand down if a person is on it, else rerun the failed jobs once.</item>
///   <item>The rerun passes: record one flake per job that failed. A job with 3 flakes in
///     14 days starts a quarantine (once per job, ever).</item>
///   <item>The rerun fails too: set <c>main_red</c> for the repo and start the diagnosis.</item>
///   <item>A pass while main is red: clear <c>main_red</c> and close Tamma's ci-broken issues.</item>
/// </list>
/// Tamma never pushes to main here; every change is a pull request a person merges.
/// </summary>
public sealed class CiHealthService
{
    /// <summary>Log tail kept on a rerun event, for a later quarantine.</summary>
    internal const int RerunLogTailChars = 4000;

    /// <summary>Log tail handed to the diagnosis.</summary>
    internal const int DiagnosisLogTailChars = 12000;

    /// <summary>Recent commits handed to the diagnosis.</summary>
    internal const int DiagnosisCommits = 15;

    private readonly ICiHealthStore _store;
    private readonly ICiHealthWorkflowStarter _workflows;
    private readonly TimeProvider _time;
    private readonly ILogger<CiHealthService> _logger;

    public CiHealthService(
        ICiHealthStore store,
        ICiHealthWorkflowStarter workflows,
        ILogger<CiHealthService> logger,
        TimeProvider? time = null)
    {
        _store = store;
        _workflows = workflows;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public async Task HandleAsync(
        Guid tenantId, CiRunCompleted run, string defaultBranch, IGitPlatformDriver driver, CancellationToken ct = default)
    {
        var success = CiHealthDecider.IsSuccess(run.Conclusion);
        if (!success && !CiHealthDecider.IsFailure(run.Conclusion)) return;

        // A repository Tamma never ran on is left alone: no rerun, no issue, no record, no model call.
        if (!await _store.HasTammaRunAsync(tenantId, run.Repository, ct).ConfigureAwait(false)) return;

        var ledger = await _store.LoadAsync(tenantId, run.Repository, ct).ConfigureAwait(false);
        var (owner, name) = SplitRepo(run.Repository);

        if (success)
        {
            await OnSuccessAsync(tenantId, run, defaultBranch, ledger, driver, owner, name, ct).ConfigureAwait(false);
            return;
        }

        var action = CiHealthDecider.OnFailure(run, ledger);
        switch (action)
        {
            case CiFailureAction.Ignore:
                return;
            case CiFailureAction.StandDown:
                await StandDownAsync(tenantId, run, "a person reran the failed run", ct).ConfigureAwait(false);
                return;
        }

        // A newer commit only stops the first rerun (its own run decides). Once Tamma's rerun
        // failed too, main is broken whatever landed since, so only a person's issue stops it.
        var human = await HumanOnItAsync(driver.Client, owner, name, defaultBranch, run.HeadSha, ledger,
            checkNewerCommit: action == CiFailureAction.Rerun, ct).ConfigureAwait(false);
        if (human is not null)
        {
            if (!ledger.HasStoodDown(run.RunId)) await StandDownAsync(tenantId, run, human, ct).ConfigureAwait(false);
            return;
        }

        if (action == CiFailureAction.Rerun)
        {
            var rerunOk = await RerunAsync(tenantId, run, driver, owner, name, ct).ConfigureAwait(false);
            if (rerunOk) return;
            // The rerun could not start: treat it as failed twice.
        }

        await BrokenAsync(tenantId, run, defaultBranch, driver, owner, name, ct).ConfigureAwait(false);
    }

    private async Task OnSuccessAsync(
        Guid tenantId, CiRunCompleted run, string defaultBranch, CiHealthLedger ledger, IGitPlatformDriver driver,
        string owner, string name, CancellationToken ct)
    {
        var flakes = CiHealthDecider.FlakesFor(run, ledger);
        if (flakes.Count > 0)
        {
            var now = _time.GetUtcNow().UtcDateTime;
            var added = new List<CiHealthRecord>();
            foreach (var job in flakes)
            {
                await _store.AppendAsync(tenantId, run.Repository, CiHealthEvents.FlakeRecorded, new Dictionary<string, object?>
                {
                    ["runId"] = run.RunId,
                    ["sha"] = run.HeadSha,
                    ["job"] = job,
                    ["runUrl"] = run.RunUrl,
                }, ct).ConfigureAwait(false);
                added.Add(new CiHealthRecord(CiHealthEvents.FlakeRecorded, now, run.RunId, run.HeadSha, job));
            }

            var updated = new CiHealthLedger(ledger.Records.Concat(added));
            foreach (var job in flakes.Where(j => updated.ShouldQuarantine(j, now)))
            {
                await _store.AppendAsync(tenantId, run.Repository, CiHealthEvents.QuarantineStarted, new Dictionary<string, object?>
                {
                    ["runId"] = run.RunId,
                    ["job"] = job,
                    ["flakeCount"] = updated.FlakeCount(job, now),
                }, ct).ConfigureAwait(false);
                await StartWorkflowAsync(new Dictionary<string, object>
                {
                    ["mode"] = CiHealthPlan.ModeQuarantine,
                    ["tenantId"] = tenantId.ToString(),
                    ["repository"] = run.Repository,
                    ["defaultBranch"] = defaultBranch,
                    ["runId"] = run.RunId,
                    ["runUrl"] = run.RunUrl ?? "",
                    ["job"] = job,
                    ["flakeCount"] = updated.FlakeCount(job, now),
                    ["logTail"] = updated.LastLogTailFor(job) ?? "",
                }, run, ct).ConfigureAwait(false);
            }
        }

        if (!ledger.RecoversWith(run.Workflow)) return;
        if (await driver.Client.GetBranchAsync(owner, name, defaultBranch, ct).ConfigureAwait(false)
                is not PlatformResult<Branch>.Ok branch
            || !string.Equals(branch.Value.Sha, run.HeadSha, StringComparison.OrdinalIgnoreCase))
            return;

        await _store.AppendAsync(tenantId, run.Repository, CiHealthEvents.MainRecovered, new Dictionary<string, object?>
        {
            ["runId"] = run.RunId,
            ["sha"] = run.HeadSha,
            ["workflow"] = run.Workflow,
        }, ct).ConfigureAwait(false);
        _logger.LogInformation("ci-health: workflow {Workflow} recovered on {Repo} at {Sha}",
            LogSanitizer.Clean(run.Workflow ?? ""), LogSanitizer.Clean(run.Repository), LogSanitizer.Clean(run.HeadSha));

        foreach (var issue in ledger.CiBrokenIssuesFor(run.Workflow))
        {
            var closed = await driver.Client.CloseIssueAsync(owner, name, issue.ToString(System.Globalization.CultureInfo.InvariantCulture),
                $"The failing CI workflow passed on main at `{run.HeadSha}`, so Tamma is closing this.",
                ct).ConfigureAwait(false);
            if (closed is not PlatformResult<Issue>.Ok)
            {
                _logger.LogWarning("ci-health: could not close ci-broken issue #{Issue} on {Repo}",
                    issue, LogSanitizer.Clean(run.Repository));
            }
        }
    }

    private async Task<bool> RerunAsync(
        Guid tenantId, CiRunCompleted run, IGitPlatformDriver driver, string owner, string name, CancellationToken ct)
    {
        var jobs = new List<string>();
        string? logTail = null;
        var rerunStarted = false;
        if (driver.Actions is { } actions)
        {
            if (await actions.ListRunJobsAsync(owner, name, run.RunId, ct).ConfigureAwait(false)
                is PlatformResult<IReadOnlyList<WorkflowJob>>.Ok listed)
            {
                jobs.AddRange(listed.Value.Where(j => CiHealthDecider.IsFailure(j.Conclusion)).Select(j => j.Name).Distinct());
            }
            if (await actions.GetRunLogTailAsync(owner, name, run.RunId, RerunLogTailChars, ct).ConfigureAwait(false)
                is PlatformResult<string>.Ok tail)
            {
                logTail = tail.Value;
            }
            rerunStarted = await actions.RerunFailedJobsAsync(owner, name, run.RunId, ct).ConfigureAwait(false)
                is PlatformResult<bool>.Ok { Value: true };
        }

        // Recorded either way: the one rerun for this failure is used up.
        await _store.AppendAsync(tenantId, run.Repository, CiHealthEvents.RerunRequested, new Dictionary<string, object?>
        {
            ["runId"] = run.RunId,
            ["sha"] = run.HeadSha,
            ["jobs"] = jobs,
            ["logTail"] = logTail,
            ["started"] = rerunStarted,
        }, ct).ConfigureAwait(false);

        if (!rerunStarted)
        {
            _logger.LogWarning("ci-health: could not rerun run {RunId} on {Repo}; treating it as failed twice",
                LogSanitizer.Clean(run.RunId), LogSanitizer.Clean(run.Repository));
        }
        return rerunStarted;
    }

    private async Task BrokenAsync(
        Guid tenantId, CiRunCompleted run, string defaultBranch, IGitPlatformDriver driver,
        string owner, string name, CancellationToken ct)
    {
        await _store.AppendAsync(tenantId, run.Repository, CiHealthEvents.MainBroken, new Dictionary<string, object?>
        {
            ["runId"] = run.RunId,
            ["sha"] = run.HeadSha,
            ["runUrl"] = run.RunUrl,
            ["workflow"] = run.Workflow,
        }, ct).ConfigureAwait(false);
        _logger.LogWarning("ci-health: main is red on {Repo} at {Sha}; Tamma's merges there are held",
            LogSanitizer.Clean(run.Repository), LogSanitizer.Clean(run.HeadSha));

        var logTail = "";
        if (driver.Actions is { } actions
            && await actions.GetRunLogTailAsync(owner, name, run.RunId, DiagnosisLogTailChars, ct).ConfigureAwait(false)
                is PlatformResult<string>.Ok tail)
        {
            logTail = tail.Value;
        }

        var commitsJson = "";
        if (await driver.Client.ListCommitsAsync(new ListCommitsRequest(owner, name, run.HeadSha), ct).ConfigureAwait(false)
            is PlatformResult<IReadOnlyList<Commit>>.Ok commits)
        {
            commitsJson = JsonSerializer.Serialize(commits.Value.Take(DiagnosisCommits).Select(c => new
            {
                sha = c.Sha,
                message = FirstLine(c.Message),
                author = c.AuthorName,
            }));
        }

        var merges = await _store.RecentTammaMergesAsync(tenantId, run.Repository, ct).ConfigureAwait(false);

        await StartWorkflowAsync(new Dictionary<string, object>
        {
            ["mode"] = CiHealthPlan.ModeBroken,
            ["tenantId"] = tenantId.ToString(),
            ["repository"] = run.Repository,
            ["defaultBranch"] = defaultBranch,
            ["runId"] = run.RunId,
            ["runUrl"] = run.RunUrl ?? "",
            ["headSha"] = run.HeadSha,
            ["logTail"] = logTail,
            ["commitsJson"] = commitsJson,
            ["tammaMergesJson"] = CiHealthPlan.SerializeTammaMerges(merges),
        }, run, ct).ConfigureAwait(false);
    }

    private async Task StandDownAsync(Guid tenantId, CiRunCompleted run, string reason, CancellationToken ct)
    {
        await _store.AppendAsync(tenantId, run.Repository, CiHealthEvents.StoodDown, new Dictionary<string, object?>
        {
            ["runId"] = run.RunId,
            ["sha"] = run.HeadSha,
            ["reason"] = reason,
        }, ct).ConfigureAwait(false);
        _logger.LogInformation("ci-health: standing down on {Repo} run {RunId}: {Reason}",
            LogSanitizer.Clean(run.Repository), LogSanitizer.Clean(run.RunId), reason);
    }

    /// <summary>
    /// Why a person is already on it, or null. A newer commit on the default branch (its own
    /// run decides), or an open ci-broken issue Tamma did not file. A lookup that fails does
    /// not stop ci-health: its steps are a rerun, an issue and pull requests a person merges.
    /// </summary>
    internal static async Task<string?> HumanOnItAsync(
        IGitPlatformClient client, string owner, string name, string defaultBranch, string headSha,
        CiHealthLedger ledger, bool checkNewerCommit, CancellationToken ct)
    {
        if (checkNewerCommit
            && await client.GetBranchAsync(owner, name, defaultBranch, ct).ConfigureAwait(false) is PlatformResult<Branch>.Ok branch
            && !string.IsNullOrEmpty(branch.Value.Sha)
            && !string.Equals(branch.Value.Sha, headSha, StringComparison.OrdinalIgnoreCase))
        {
            return $"a newer commit ({CiHealthPlan.ShortSha(branch.Value.Sha)}) is on {defaultBranch}";
        }

        if (await client.ListIssuesAsync(new ListIssuesRequest(owner, name, "open", [CiHealthLabels.CiBroken]), ct).ConfigureAwait(false)
            is PlatformResult<IReadOnlyList<Issue>>.Ok issues)
        {
            var mine = ledger.TammaCiBrokenIssues;
            var theirs = issues.Value.FirstOrDefault(i => !int.TryParse(i.Number, out var n) || !mine.Contains(n));
            if (theirs is not null) return $"a person has an open ci-broken issue (#{theirs.Number})";
        }

        return null;
    }

    private async Task StartWorkflowAsync(Dictionary<string, object> input, CiRunCompleted run, CancellationToken ct)
    {
        try
        {
            await _workflows.StartAsync(input, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "ci-health: could not start the ci-health workflow ({Mode}) for {Repo} run {RunId}",
                input["mode"], LogSanitizer.Clean(run.Repository), LogSanitizer.Clean(run.RunId));
            var tenant = Guid.Parse((string)input["tenantId"]);
            await _store.AppendAsync(tenant, run.Repository, CiHealthEvents.Failed, new Dictionary<string, object?>
            {
                ["runId"] = run.RunId,
                ["sha"] = run.HeadSha,
                ["step"] = "start-workflow",
                ["mode"] = input["mode"],
            }, ct).ConfigureAwait(false);
        }
    }

    private static string FirstLine(string? message)
    {
        if (string.IsNullOrEmpty(message)) return "";
        var i = message.IndexOf('\n');
        return i < 0 ? message : message[..i];
    }

    internal static (string Owner, string Name) SplitRepo(string repository)
    {
        var parts = repository.Split('/', 2);
        return parts.Length == 2 ? (parts[0], parts[1]) : (repository, "");
    }
}
