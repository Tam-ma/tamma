using System.Globalization;
using Microsoft.Extensions.Logging;
using Tamma.Api.Services.Access;
using Tamma.Core.StatusAnswer;
using Tamma.Platforms.Abstractions;
using Tamma.Platforms.Abstractions.Models;

namespace Tamma.Api.Services.StatusAnswer;

/// <summary>
/// Step 5 (<c>fix-stale</c>, <c>orchestrator</c> bookkeeping) — for every stale PR body,
/// doc, or label detected by <c>reconcile</c>:
/// <list type="bullet">
///   <item>When a stale PR body has a resolvable repository &amp; PR number and a connected platform
///     driver, updates the stale PR body (appending a live-truth reconciliation notice) or falls back
///     to flagging a follow-up event.</item>
///   <item>Writes no event itself: the service logs <see cref="StatusAnswerEvents.StaleFlagged"/> and
///     <see cref="StatusAnswerEvents.StaleFixed"/> from the returned records and saves them after the reply.</item>
/// </list>
/// </summary>
public sealed class StatusAnswerStaleFixer : IStatusAnswerStaleFixer
{
    private readonly IPlatformResolver? _platforms;
    private readonly IRepoAccessEvaluator? _repoAccess;
    private readonly ILogger<StatusAnswerStaleFixer> _logger;

    public StatusAnswerStaleFixer(
        ILogger<StatusAnswerStaleFixer> logger,
        IPlatformResolver? platforms = null,
        IRepoAccessEvaluator? repoAccess = null)
    {
        _repoAccess = repoAccess;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _platforms = platforms;
    }

    public async Task<IReadOnlyList<StaleFixRecord>> FixStaleAsync(
        Guid runId,
        StatusAnswerRequest request,
        IReadOnlyList<StaleArtifact> staleArtifacts,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(staleArtifacts);

        var results = new List<StaleFixRecord>();
        foreach (var artifact in staleArtifacts)
        {
            ct.ThrowIfCancellationRequested();
            results.Add(await TryApplyBookkeepingFixAsync(runId, request, artifact, ct).ConfigureAwait(false));
        }

        return results;
    }

    private async Task<StaleFixRecord> TryApplyBookkeepingFixAsync(
        Guid runId,
        StatusAnswerRequest request,
        StaleArtifact artifact,
        CancellationToken ct)
    {
        if (string.Equals(artifact.ArtifactKind, "pr-body", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(artifact.Repository)
            && artifact.PullRequestNumber is { } prNum and > 0
            && _platforms is not null
            && await CanEditRepositoryAsync(request, artifact.Repository!, ct).ConfigureAwait(false))
        {
            var parts = artifact.Repository!.Split('/');
            if (parts.Length == 2 && !parts.Any(string.IsNullOrWhiteSpace))
            {
                try
                {
                    var driver = await _platforms.ResolveForTenantAsync(request.TenantId, ct).ConfigureAwait(false);
                    if (driver is not null)
                    {
                        var owner = parts[0].Trim();
                        var repo = parts[1].Trim();
                        var prStr = prNum.ToString(CultureInfo.InvariantCulture);

                        var currentPr = await driver.Client.GetPullRequestAsync(owner, repo, prStr, ct).ConfigureAwait(false);
                        if (currentPr is PlatformResult<PullRequest>.Ok(var pr))
                        {
                            var marker = $"<!-- tamma:status-reconciled:{artifact.AuthoritativeSourceId} -->";
                            var existingBody = pr.Body ?? string.Empty;
                            // Someone may have corrected the body since it was read: then there is nothing to fix.
                            if (!LiveStatusAnswerSourceGatherer.StalePrBodyClaimRegex().IsMatch(existingBody))
                            {
                                return new StaleFixRecord(
                                    Artifact: artifact,
                                    ActionTaken: "already_corrected",
                                    Detail: $"PR #{prNum} body no longer has the stale claim.",
                                    ReferenceLink: pr.HtmlUrl);
                            }
                            if (!existingBody.Contains(marker, StringComparison.Ordinal))
                            {
                                var notice = $"\n\n{marker}\n> **Status update (live source):** `{artifact.AuthoritativeState}` " +
                                             $"(supersedes stale \"{artifact.StaleClaim}\"; see {artifact.AuthoritativeLink}).";
                                var updateRes = await driver.Client.UpdatePullRequestAsync(
                                    new UpdatePullRequestRequest(owner, repo, prStr, Title: null, Body: existingBody + notice),
                                    ct).ConfigureAwait(false);

                                if (updateRes is PlatformResult<PullRequest>.Ok(var updated))
                                {
                                    return new StaleFixRecord(
                                        Artifact: artifact,
                                        ActionTaken: "updated_pr_body",
                                        Detail: $"Updated PR #{prNum} body with live state '{artifact.AuthoritativeState}' from {artifact.AuthoritativeSourceId}.",
                                        ReferenceLink: updated.HtmlUrl);
                                }
                            }
                            else
                            {
                                return new StaleFixRecord(
                                    Artifact: artifact,
                                    ActionTaken: "already_reconciled",
                                    Detail: $"PR #{prNum} body already contains live-source reconciliation note for {artifact.AuthoritativeSourceId}.",
                                    ReferenceLink: pr.HtmlUrl);
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "status-answer fix-stale: failed to update PR body {Repo}#{Pr}; recording follow-up flag.",
                        artifact.Repository, prNum);
                }
            }
        }

        return new StaleFixRecord(
            Artifact: artifact,
            ActionTaken: "flagged_followup",
            Detail: $"Flagged stale {artifact.ArtifactKind} ({artifact.ArtifactTitle}) for follow-up; live source {artifact.AuthoritativeSourceId} reports '{artifact.AuthoritativeState}'.",
            ReferenceLink: artifact.ArtifactLink);
    }

    /// <summary>
    /// The PR body is edited with the tenant's platform credentials, so it is edited only for a person
    /// who could change that repository themselves (at least <see cref="RepoAccessLevels.Contribute"/>).
    /// Anyone else gets the stale body flagged for follow-up instead. No evaluator or no person means no edit.
    /// </summary>
    private async Task<bool> CanEditRepositoryAsync(StatusAnswerRequest request, string repository, CancellationToken ct)
    {
        if (_repoAccess is null || request.ActingUserId == Guid.Empty)
            return false;
        try
        {
            var level = await _repoAccess.GetEffectiveAccessLevelAsync(
                request.ActingUserId, request.TenantId, null, repository, ct).ConfigureAwait(false);
            return RepoAccessLevels.IsAtLeast(level, RepoAccessLevels.Contribute);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "status-answer fix-stale: access check failed for {Repo}; flagging only.", repository);
            return false;
        }
    }
}
