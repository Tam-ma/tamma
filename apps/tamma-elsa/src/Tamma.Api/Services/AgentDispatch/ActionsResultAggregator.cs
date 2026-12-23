using System.IO.Compression;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.AgentDispatch.Models;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Tamma.Platforms.Abstractions;
using PModels = Tamma.Platforms.Abstractions.Models;

namespace Tamma.Api.Services.AgentDispatch;

/// <summary>
/// Story 38-2 (AC4) / Epic 31 P3 (seam 6) — the server-side collect
/// aggregation behind <c>GET .../runs/{id}/results</c>, now speaking ONLY the
/// resolved platform driver's <see cref="IGitPlatformActionsClient"/> /
/// <see cref="IGitPlatformClient"/> surfaces (the GitHub-only
/// <c>IGitHubActionsClient</c> seam is gone).
///
/// <para>Data sources, in priority order (unchanged from story 19-4):</para>
/// <list type="number">
///   <item><b>Result artifact</b> (<c>tamma-result/result.json</c>) — authoritative
///     Success / TokensUsed / DurationSeconds / AgentLogSummary.</item>
///   <item><b>PR data</b> — PrNumber / PrUrl for the branch.</item>
///   <item><b>Branch file changes</b> — FilesChanged fallback.</item>
///   <item><b>Commit reads</b> — CommitSha fallback (newest commit on the branch).</item>
/// </list>
///
/// <para><b>Capability degradation (plan §4).</b> A typed
/// <c>capability_unsupported</c> on any collect sub-read SKIPS that source
/// WITH ONE <c>AGENT_DISPATCH.COLLECT_STEP.SKIPPED</c> DCB audit event per
/// skipped source (never a throw, never silent) — the aggregation composes
/// whatever the platform can answer. Other sub-read failures stay best-effort
/// exactly as before (logged, source skipped, no event).</para>
///
/// <para>Never throws for "expected" failure modes; a genuinely unexpected
/// exception propagates to the mediation service's guarded envelope
/// (typed <c>PLATFORM_ERROR</c>, never a raw 5xx).</para>
/// </summary>
public interface IActionsResultAggregator
{
    Task<AgentRunResultsResult> AggregateAsync(
        IGitPlatformDriver driver, Guid? tenantId, string owner, string repo, long runId,
        CollectAgentRunRequest request, CancellationToken ct = default);
}

/// <inheritdoc />
public sealed class ActionsResultAggregator : IActionsResultAggregator
{
    private const string ResultArtifactName = "tamma-result";
    private const string ResultArtifactFileName = "result.json";
    private const string DefaultBaseBranch = "main";

    /// <summary>DCB audit event for one capability-skipped collect source.</summary>
    internal const string CollectStepSkippedEventType = "AGENT_DISPATCH.COLLECT_STEP.SKIPPED";

    private readonly IEventRepository _events;
    private readonly ILogger<ActionsResultAggregator>? _logger;

    public ActionsResultAggregator(
        IEventRepository events,
        ILogger<ActionsResultAggregator>? logger = null)
    {
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _logger = logger;
    }

    public async Task<AgentRunResultsResult> AggregateAsync(
        IGitPlatformDriver driver, Guid? tenantId, string owner, string repo, long runId,
        CollectAgentRunRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(driver);
        ArgumentNullException.ThrowIfNull(request);
        var branch = request.BranchName;

        // 1. Result artifact — authoritative token counts / error.
        // Where the platform has named artifacts, a run without a readable result is not a
        // success. Where it has none (GitLab), only the run's conclusion can say.
        AgentResultArtifact? artifact = null;
        string? resultProblem = null;
        var canHaveResult = true;
        if (driver.Actions is null || !driver.Capabilities.Contains(PlatformCapability.NamedRunArtifacts))
        {
            canHaveResult = false;
            await EmitSkippedAsync(tenantId, $"{owner}/{repo}", runId, "result_artifact",
                driver.Actions is null
                    ? "the resolved driver has no Actions surface"
                    : "this platform does not list a run's artifacts by name", ct).ConfigureAwait(false);
        }
        else
        {
            try
            {
                var read = await DownloadArtifactJsonAsync(driver.Actions, tenantId, owner, repo, runId,
                    ResultArtifactName, ResultArtifactFileName, "result_artifact", ct).ConfigureAwait(false);
                canHaveResult = !read.Unsupported;
                resultProblem = read.Problem;
                if (read.Json is not null)
                {
                    artifact = AgentResultArtifactParser.ParseResultJson(read.Json);
                    if (artifact is null) resultProblem = "it is not a result Tamma can read";
                }
            }
            catch (Exception ex)
            {
                resultProblem = "it could not be downloaded or opened";
                _logger?.LogWarning(ex,
                    "Failed to download result artifact for run {RunId}; will fall back to git state", runId);
            }
        }

        // 1b. A review's exact-string check: its own artifact (runner 1.16.0+).
        AgentExactCheckReport? exact = null;
        if (driver.Actions is not null && artifact?.Review is not null)
            exact = await DownloadExactCheckAsync(driver.Actions, tenantId, owner, repo, runId, ct).ConfigureAwait(false);

        // 2. PR lookup by head branch (open PRs targeting the default base).
        var pr = await TryFindPullRequestAsync(driver.Client, tenantId, owner, repo, runId, branch, ct).ConfigureAwait(false);

        // 3. Branch file changes relative to the default branch.
        var files = await TryListFileChangesAsync(driver.Client, tenantId, owner, repo, runId, branch, ct).ConfigureAwait(false);

        // 4. Newest commit on the branch — the head SHA fallback.
        // A review verdict or a scan report is for the commit the run itself names. The
        // branch's live head is never put in its place: that would pin the merge to a
        // commit nobody judged.
        var judgesACommit = artifact?.Review is not null || artifact?.SecurityScan is not null;
        var headCommitSha = artifact?.CommitSha
            ?? (judgesACommit ? null : await TryReadHeadShaAsync(driver.Client, owner, repo, branch, ct).ConfigureAwait(false));

        // 5. Merge sources into a unified result.
        var agentSuccess = DetermineSuccess(request.Conclusion, artifact, canHaveResult);
        var filesChanged = artifact?.FilesChanged
            ?? files?.Select(f => f.Path).ToArray()
            ?? Array.Empty<string>();
        var commitSha = headCommitSha ?? string.Empty;
        var prNumber = artifact?.PrNumber ?? pr?.Number;
        var prUrl = pr?.Url;

        string? errorMessage = artifact?.ErrorMessage;
        if (string.IsNullOrEmpty(errorMessage) && !agentSuccess)
        {
            if (!string.Equals(request.Conclusion, "success", StringComparison.OrdinalIgnoreCase))
            {
                errorMessage = artifact is null
                    ? $"Agent workflow completed with conclusion: {request.Conclusion}; no result artifact found"
                    : $"Agent workflow completed with conclusion: {request.Conclusion}";
            }
            else if (artifact is null)
            {
                errorMessage = $"The run ended as a success, but its result cannot be used: {resultProblem}. So it does not count as one.";
            }
        }

        var durationSeconds = artifact?.DurationSeconds ?? request.DurationSeconds;

        // A verdict or a scan report is used only when it is provably this run's and, for a
        // scan, for the commit the branch is at now. Anything else is dropped: the review
        // then has no verdict and the scan is unavailable. Never a pass by default.
        var review = artifact?.Review;
        var scan = artifact?.SecurityScan;
        var unusable = ResultSessionMismatch(artifact, request.CorrelationId);
        if (unusable is null && scan is not null)
        {
            var branchHead = await TryReadHeadShaAsync(driver.Client, owner, repo, branch, ct).ConfigureAwait(false);
            unusable = ScanCommitMismatch(scan.HeadSha, branchHead, branch);
        }
        if (unusable is null && review is not null && string.IsNullOrWhiteSpace(commitSha))
            unusable = ReviewWithoutCommit;
        if (unusable is not null)
        {
            review = null;
            scan = null;
            agentSuccess = false;
            errorMessage = unusable;
            _logger?.LogWarning("Result of run {RunId} for {Owner}/{Repo} is not used: {Reason}", runId, owner, repo, unusable);
        }

        return new AgentRunResultsResult
        {
            Success = true, // mediation succeeded — the aggregation ran (agent success rides in AgentSuccess).
            CredentialSource = AgentDispatchCredentialSources.Installation,
            AgentSuccess = agentSuccess,
            PrNumber = prNumber,
            PrUrl = prUrl,
            CommitSha = commitSha,
            CommitShaFromResult = unusable is null && !string.IsNullOrWhiteSpace(artifact?.CommitSha),
            FilesChanged = filesChanged,
            // The compare-range commit count did not survive the platform
            // abstraction (no base...head compare verb); 0 = "not computed".
            CommitsCount = 0,
            // Check-run reads are platform-specific and not abstracted; null =
            // "unknown" (the same value a still-pending check produced before).
            ChecksPassed = null,
            TokensUsed = artifact?.TokensUsed ?? 0,
            DurationSeconds = durationSeconds,
            // The runner removes its own secret values; credential shapes it could not know
            // (a token the agent printed from a file, user:password in a URL) are removed here.
            ErrorMessage = Tamma.Core.Redaction.CredentialRedactor.RedactKeepLines(errorMessage),
            AgentLogSummary = Tamma.Core.Redaction.CredentialRedactor.RedactKeepLines(artifact?.AgentLogSummary),
            AgentProvider = artifact?.AgentProvider ?? request.AgentProvider,
            AgentVersion = artifact?.AgentVersion,
            ReviewDecision = review?.Decision,
            // The verdict, the comments and the scan are free text the agent or the scanners
            // wrote: the same credential shapes are removed from every string. The task report
            // is NOT redacted: flows act on its exact values (the db flow re-runs the dry run's
            // statement; the debug flows' leak check must see a credential to report it).
            ReviewSummary = Tamma.Core.Redaction.CredentialRedactor.RedactKeepLines(review?.Summary),
            ReviewComments = review?.Comments
                .Select(c => c with
                {
                    File = Tamma.Core.Redaction.CredentialRedactor.RedactKeepLines(c.File) ?? "",
                    Comment = Tamma.Core.Redaction.CredentialRedactor.RedactKeepLines(c.Comment) ?? "",
                })
                .ToList(),
            SecurityScanJson = Tamma.Core.Redaction.CredentialRedactor.RedactJsonStrings(scan?.ToJson()),
            ReportJson = unusable is null ? artifact?.Report : null,
            FailureKind = agentSuccess ? null : artifact?.FailureKind,
            // The exact-string check runs after the result is written, so its time comes last.
            Phases = exact?.Ms is { } exactMs && artifact is not null
                ? (artifact.Phases ?? Array.Empty<AgentRunPhase>()).Append(new AgentRunPhase(AgentRunPhase.Exact, exactMs)).ToList()
                : artifact?.Phases,
            AgentModel = artifact?.AgentModel,
            // Another session's (or an unusable) result's measurements and checks are not this run's.
            Tests = unusable is null ? artifact?.Tests : null,
            TestCheck = unusable is null ? artifact?.TestCheck : null,
            Unavailable = unusable is null ? artifact?.Unavailable : null,
            RefusedAddresses = unusable is null ? artifact?.RefusedAddresses : null,
            ExactCheck = unusable is null ? exact?.Strings : null,
            CorrelationId = request.CorrelationId,
        };
    }

    /// <summary>
    /// Why a result is not this run's: it names a different Tamma session. Runs dispatched on
    /// a shared ref (reviews and scans run on the base branch) are told apart by session, so
    /// another session's result must never be read as this one's. Null when it matches or
    /// carries no session (an older runner).
    /// </summary>
    /// <summary>A verdict that names no commit cannot be tied to what is merged: unreadable.</summary>
    internal const string ReviewWithoutCommit = "The review result names no commit, so its verdict is not used.";

    internal static string? ResultSessionMismatch(AgentResultArtifact? artifact, string? expectedSession)
    {
        if (artifact is null || string.IsNullOrWhiteSpace(artifact.TammaSessionId) || string.IsNullOrWhiteSpace(expectedSession))
            return null;
        return string.Equals(artifact.TammaSessionId, expectedSession, StringComparison.Ordinal)
            ? null
            : $"The result belongs to session '{artifact.TammaSessionId}', not '{expectedSession}', so it is not used.";
    }

    /// <summary>
    /// Why a scan report cannot be used for the branch as it is now: the report names no
    /// commit, the branch head could not be read, or they differ. Null when they match.
    /// </summary>
    internal static string? ScanCommitMismatch(string? scannedSha, string? branchHeadSha, string branch)
    {
        if (string.IsNullOrWhiteSpace(scannedSha))
            return "The security scan report does not say which commit it scanned, so it is not used.";
        if (string.IsNullOrWhiteSpace(branchHeadSha))
            return $"Could not read the head of '{branch}' to confirm the security scan is for it, so the report is not used.";
        return string.Equals(scannedSha.Trim(), branchHeadSha.Trim(), StringComparison.OrdinalIgnoreCase)
            ? null
            : $"The security scan is for commit {Short(scannedSha)}, but '{branch}' is now at {Short(branchHeadSha)}, so the report is not used.";
    }

    private static string Short(string sha) => sha.Trim().Length > 12 ? sha.Trim()[..12] : sha.Trim();

    /// <summary>
    /// The exact-string check of a review run (runner 1.16.0+): its own artifact, uploaded
    /// after the result, because the check runs the branch's code. Null when the run has none.
    /// </summary>
    private async Task<AgentExactCheckReport?> DownloadExactCheckAsync(
        IGitPlatformActionsClient actions, Guid? tenantId, string owner, string repo, long runId, CancellationToken ct)
    {
        try
        {
            var (json, _, _) = await DownloadArtifactJsonAsync(
                actions, tenantId, owner, repo, runId, AgentResultArtifactParser.ExactCheckArtifactName,
                AgentResultArtifactParser.ExactCheckFileName, source: null, ct).ConfigureAwait(false);
            return json is null ? null : AgentResultArtifactParser.ParseExactCheckJson(json);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "Could not read the exact-string check of run {RunId}", runId);
            return null;
        }
    }

    /// <summary>A file read from an artifact, or why there is none. Unsupported: the platform cannot have one.</summary>
    private readonly record struct ArtifactFile(string? Json, string? Problem, bool Unsupported = false);

    /// <summary>
    /// One JSON file from a run's artifact, capped. The artifact and the file must have exactly
    /// these names, and there must be exactly one of each. <paramref name="source"/> names the
    /// collect source for a capability-skipped event; null emits none.
    /// </summary>
    private async Task<ArtifactFile> DownloadArtifactJsonAsync(
        IGitPlatformActionsClient actions, Guid? tenantId, string owner, string repo, long runId,
        string artifactName, string fileName, string? source, CancellationToken ct)
    {
        var runIdText = runId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var listRes = await actions.ListRunArtifactsAsync(owner, repo, runIdText, ct).ConfigureAwait(false);
        if (listRes is not PlatformResult<IReadOnlyList<PModels.Artifact>>.Ok listOk)
        {
            if (source is not null && listRes is PlatformResult<IReadOnlyList<PModels.Artifact>>.Failed f
                && PlatformErrorText.IsCapabilityUnsupported(f.Error))
            {
                await EmitSkippedAsync(tenantId, $"{owner}/{repo}", runId, source,
                    "artifact listing is capability_unsupported on this platform", ct).ConfigureAwait(false);
                return new ArtifactFile(null, null, Unsupported: true);
            }
            _logger?.LogInformation("Artifact listing failed for run {RunId}; falling back to git state", runId);
            return new ArtifactFile(null, "the run's artifacts could not be listed");
        }

        var named = listOk.Value.Where(a => string.Equals(a.Name, artifactName, StringComparison.Ordinal)).ToList();
        // SizeBytes 0 + empty URL encodes "expired" in the platform model.
        var problem = named.Count switch
        {
            0 => $"the run has no artifact named '{artifactName}'",
            > 1 => $"the run has {named.Count} artifacts named '{artifactName}'",
            _ when named[0].SizeBytes == 0 && string.IsNullOrEmpty(named[0].DownloadUrl) => $"the artifact '{artifactName}' has expired",
            _ => null,
        };
        if (problem is not null)
        {
            _logger?.LogInformation(
                "Artifact {Artifact} not used for run {RunId}: {Problem} (count={Count})",
                artifactName, runId, problem, listOk.Value.Count);
            return new ArtifactFile(null, problem);
        }
        var result = named[0];

        var downloadRes = await actions.DownloadArtifactAsync(owner, repo, result.Id, ct).ConfigureAwait(false);
        if (downloadRes is not PlatformResult<Stream>.Ok streamOk)
        {
            if (source is not null && downloadRes is PlatformResult<Stream>.Failed df
                && PlatformErrorText.IsCapabilityUnsupported(df.Error))
            {
                await EmitSkippedAsync(tenantId, $"{owner}/{repo}", runId, source,
                    "artifact download is capability_unsupported on this platform", ct).ConfigureAwait(false);
                return new ArtifactFile(null, null, Unsupported: true);
            }
            return new ArtifactFile(null, $"the artifact '{artifactName}' could not be downloaded");
        }

        byte[] zipBytes;
        await using (var stream = streamOk.Value)
        using (var buffer = new MemoryStream())
        {
            try
            {
                await stream.CopyToAsync(buffer, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("artifact_too_large"))
            {
                _logger?.LogWarning(
                    "Result artifact for run {RunId} exceeded the driver byte cap; skipping", runId);
                return new ArtifactFile(null, $"the artifact '{artifactName}' is too large");
            }
            zipBytes = buffer.ToArray();
        }
        if (zipBytes.Length == 0) return new ArtifactFile(null, $"the artifact '{artifactName}' is empty");

        using var ms = new MemoryStream(zipBytes);
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read);

        var entries = archive.Entries.Where(e => string.Equals(e.FullName, fileName, StringComparison.Ordinal)).ToList();
        if (entries.Count != 1)
        {
            _logger?.LogWarning("Zip artifact for run {RunId} holds {Count} files named {FileName}, not one", runId, entries.Count, fileName);
            return new ArtifactFile(null, $"the artifact '{artifactName}' holds {entries.Count} files named '{fileName}', not one");
        }
        var entry = entries[0];

        // Review-session 2026-04-20 finding 6: cap the decompressed entry size.
        if (entry.Length > AgentResultArtifactParser.MaxResultJsonBytes)
        {
            _logger?.LogWarning(
                "result.json entry for run {RunId} exceeds cap: declared length={Length} cap={Cap}",
                runId, entry.Length, AgentResultArtifactParser.MaxResultJsonBytes);
            return new ArtifactFile(null, $"'{fileName}' is too large");
        }

        using var entryStream = entry.Open();
        using var limited = new LimitedStream(entryStream, AgentResultArtifactParser.MaxResultJsonBytes);
        using var reader = new StreamReader(limited);
        string json;
        try
        {
            json = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        }
        catch (ArtifactTooLargeException ex)
        {
            _logger?.LogWarning(
                "result.json entry for run {RunId} exceeded decompressed cap {Limit}; rejecting", runId, ex.Limit);
            return new ArtifactFile(null, $"'{fileName}' is too large");
        }
        return new ArtifactFile(json, null);
    }

    private sealed record PrProjection(int Number, string Url);

    private async Task<PrProjection?> TryFindPullRequestAsync(
        IGitPlatformClient client, Guid? tenantId, string owner, string repo, long runId, string branch, CancellationToken ct)
    {
        try
        {
            var res = await client.ListOpenPullRequestsForBranchAsync(
                owner, repo, branch, DefaultBaseBranch, ct).ConfigureAwait(false);
            if (res is PlatformResult<IReadOnlyList<PModels.PullRequest>>.Ok ok)
            {
                var pr = ok.Value
                    .Select(p => new PrProjection(int.TryParse(p.Number, out var n) ? n : 0, p.HtmlUrl))
                    .OrderByDescending(p => p.Number)
                    .FirstOrDefault();
                return pr;
            }
            if (res is PlatformResult<IReadOnlyList<PModels.PullRequest>>.Failed f
                && PlatformErrorText.IsCapabilityUnsupported(f.Error))
            {
                await EmitSkippedAsync(tenantId, $"{owner}/{repo}", runId, "pr_lookup",
                    "PR-for-branch lookup is capability_unsupported on this platform", ct).ConfigureAwait(false);
            }
            return null;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "PR lookup failed for {Owner}/{Repo} head={Branch}", owner, repo, branch);
            return null;
        }
    }

    private async Task<IReadOnlyList<PModels.PrFile>?> TryListFileChangesAsync(
        IGitPlatformClient client, Guid? tenantId, string owner, string repo, long runId, string branch, CancellationToken ct)
    {
        try
        {
            var res = await client.ListBranchFileChangesAsync(
                new PModels.ListBranchFileChangesRequest(owner, repo, branch), ct).ConfigureAwait(false);
            if (res is PlatformResult<IReadOnlyList<PModels.PrFile>>.Ok ok) return ok.Value;
            if (res is PlatformResult<IReadOnlyList<PModels.PrFile>>.Failed f
                && PlatformErrorText.IsCapabilityUnsupported(f.Error))
            {
                await EmitSkippedAsync(tenantId, $"{owner}/{repo}", runId, "file_changes",
                    "branch file-change reads are capability_unsupported on this platform", ct).ConfigureAwait(false);
            }
            return null;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "File-change read failed for {Owner}/{Repo}@{Branch}", owner, repo, branch);
            return null;
        }
    }

    private async Task<string?> TryReadHeadShaAsync(
        IGitPlatformClient client, string owner, string repo, string branch, CancellationToken ct)
    {
        try
        {
            var res = await client.GetBranchAsync(owner, repo, branch, ct).ConfigureAwait(false);
            return res is PlatformResult<PModels.Branch>.Ok ok ? ok.Value.Sha : null;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Head-SHA read failed for {Owner}/{Repo}@{Branch}", owner, repo, branch);
            return null;
        }
    }

    private async Task EmitSkippedAsync(
        Guid? tenantId, string repo, long runId, string step, string detail, CancellationToken ct)
    {
        _ = ct;
        try
        {
            await _events.AppendAsync(new DomainEvent
            {
                Id = Guid.NewGuid(),
                Type = CollectStepSkippedEventType,
                TenantId = tenantId,
                Tags = JsonSerializer.Serialize(new
                {
                    tenantId = tenantId?.ToString(),
                    repo,
                    runId = runId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    step,
                    failureCode = PlatformErrorText.CapabilityUnsupportedCode,
                }),
                Metadata = JsonSerializer.Serialize(new { workflowVersion = "1.0.0", eventSource = "system" }),
                Data = JsonSerializer.Serialize(new { detail }),
                CreatedAt = DateTime.UtcNow,
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex,
                "AGENT_DISPATCH.COLLECT_STEP.SKIPPED event append failed (step={Step}); the aggregation still returns", step);
        }
    }

    /// <summary>
    /// A run succeeded only when the platform and the run's result both say so. A missing or
    /// unreadable result is not a success. Only where the platform cannot have a result
    /// (<paramref name="canHaveResult"/> false) does the conclusion decide alone.
    /// </summary>
    internal static bool DetermineSuccess(string conclusion, AgentResultArtifact? artifact, bool canHaveResult) =>
        string.Equals(conclusion, "success", StringComparison.OrdinalIgnoreCase)
        && (canHaveResult ? artifact is { Success: true } : artifact is null or { Success: true });
}
