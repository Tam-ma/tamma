using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tamma.Api.Services.Git;
using Tamma.Core.BranchSync;
using Tamma.Core.Git;
using Tamma.Core.Logging;
using Tamma.Platforms.Abstractions;
using PModels = Tamma.Platforms.Abstractions.Models;

namespace Tamma.Api.Services.Webhooks.Handlers;

/// <summary>
/// branch-sync, base moved: a push to a branch starts one <c>branch-sync</c> run per open
/// Tamma pull request that targets it (<c>adl/</c> or <c>tamma/</c> branch, not a draft).
///
/// <para>Each run is started with <c>conflictsOnly=true</c>: a pull request that is merely
/// behind is left alone (it is updated at merge time); only one that now conflicts gets
/// its conflicts resolved, and CI re-runs (<c>reTest=true</c>). Drafts are skipped: the
/// cycle is still working on them and syncs right before its own CI gate.</para>
///
/// <para>GitHub only: it is the one platform with the update-branch call.</para>
/// </summary>
public sealed class BasePushBranchSyncWebhookHandler : IWebhookHandler
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<BasePushBranchSyncWebhookHandler> _logger;

    public BasePushBranchSyncWebhookHandler(
        IServiceScopeFactory scopeFactory,
        ILogger<BasePushBranchSyncWebhookHandler> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public PlatformKind Kind => PlatformKind.GitHub;

    public string EventTypePattern => "push";

    public async Task HandleAsync(PlatformWebhookEvent evt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(evt);

        var baseBranch = PushedBranch(evt.ParsedJson);
        var repo = evt.RepoFullName;
        // A push to a Tamma branch is the cycle's own work, not a base that moved.
        if (baseBranch is null || string.IsNullOrWhiteSpace(repo) || TammaBranchNames.IsTammaBranch(baseBranch))
            return;

        using var scope = _scopeFactory.CreateScope();
        var git = scope.ServiceProvider.GetRequiredService<IGitMediationService>();
        var prs = await git.ListConflictingTammaPullRequestsAsync(evt.TenantId, repo, baseBranch, ct).ConfigureAwait(false);
        if (prs is null)
        {
            _logger.LogWarning("Could not list open pull requests on {Base} in {Repo}; no branch-sync started",
                LogSanitizer.Clean(baseBranch), LogSanitizer.Clean(repo));
            return;
        }

        var elsa = scope.ServiceProvider.GetRequiredService<IElsaWorkflowService>();
        foreach (var pr in SelectPullRequests(prs, repo, baseBranch))
        {
            try
            {
                await elsa.StartWorkflowAsync("branch-sync", BuildInput(repo, baseBranch, pr, evt.TenantId)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One PR's failed start must not stop the others; the merge gate syncs again.
                _logger.LogError(ex, "Could not start branch-sync for {Repo}#{Pr}", LogSanitizer.Clean(repo), pr.Number);
            }
        }
    }

    /// <summary>The branch a push event moved (<c>refs/heads/x</c> → <c>x</c>), or null for a
    /// tag, a deleted branch or an unreadable payload.</summary>
    internal static string? PushedBranch(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (root.TryGetProperty("deleted", out var deleted) && deleted.ValueKind == JsonValueKind.True) return null;
        if (!root.TryGetProperty("ref", out var r) || r.ValueKind != JsonValueKind.String) return null;
        const string prefix = "refs/heads/";
        var value = r.GetString() ?? "";
        return value.StartsWith(prefix, StringComparison.Ordinal) && value.Length > prefix.Length
            ? value[prefix.Length..]
            : null;
    }

    /// <summary>Open, non-draft Tamma pull requests that target the pushed branch.</summary>
    internal static IEnumerable<PModels.PullRequest> SelectPullRequests(IEnumerable<PModels.PullRequest> prs, string repo, string baseBranch)
        => prs.Where(pr => GitMediationService.IsTammaSyncCandidate(pr, repo, baseBranch)
                           && BranchSyncDecision.Decide(pr.Mergeable, pr.MergeableState) == BranchSyncAction.Conflict
                           && int.TryParse(pr.Number, out var number) && number > 0);

    internal static Dictionary<string, object> BuildInput(string repo, string baseBranch, PModels.PullRequest pr, Guid? tenantId)
        => new()
        {
            ["repository"] = repo,
            ["prNumber"] = int.TryParse(pr.Number, out var n) ? n : 0,
            ["branchName"] = pr.SourceBranch,
            ["baseBranch"] = baseBranch,
            ["issueNumber"] = TammaBranchNames.IssueNumber(pr.SourceBranch) ?? 0,
            ["tenantId"] = tenantId?.ToString("D") ?? "",
            ["workItemJson"] = JsonSerializer.Serialize(new { title = pr.Title, body = pr.Body }),
            ["reTest"] = true,
            ["conflictsOnly"] = true,
        };
}
