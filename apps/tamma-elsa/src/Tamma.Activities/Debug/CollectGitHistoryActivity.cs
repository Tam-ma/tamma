using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Text.Json.Serialization;
using Tamma.Activities.ADL;
using Tamma.Activities.Debug.Models;
using Tamma.Activities.LlmCall;

namespace Tamma.Activities.Debug;

/// <summary>
/// Collects git history context: recent commits, diffs, and real bounded <c>git blame</c>
/// information. For RuntimeError mode, emphasizes a wider commit window. Part of the
/// parallel Fork.
/// </summary>
[Activity(
    "Tamma.Debug",
    "Collect Git History",
    "Gather recent commits, diffs, and blame info for debugging",
    Kind = ActivityKind.Task
)]
public class CollectGitHistoryActivity : CodeActivity<GitHistoryContext>
{
    private readonly ILogger<CollectGitHistoryActivity>? _logger;
    private readonly TammaApiClient? _apiClient;
    private readonly IConfiguration? _configuration;

    /// <summary>Repository URL or local repository path</summary>
    [Input(Description = "Repository URL or local repository path")]
    public Input<string> RepositoryUrl { get; set; } = default!;

    /// <summary>Branch name or commit ref</summary>
    [Input(Description = "Branch name or commit ref")]
    public Input<string> BranchName { get; set; } = default!;

    /// <summary>Debug context mode</summary>
    [Input(Description = "Debug context mode")]
    public Input<string> DebugContextMode { get; set; } = default!;

    [Input(Description = "Tenant id (GUID string) for BYOK token resolution; empty = single-user/platform")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    /// <summary>Optional local workspace/repository root for direct git log and git blame reads</summary>
    [Input(Description = "Optional local workspace/repository root for direct git log/blame reads")]
    public Input<string?> WorkspaceRoot { get; set; } = new((string?)null);

    /// <summary>Optional files (file or file:line / file:start-end) to focus git blame</summary>
    [Input(Description = "Optional relevant files to focus git blame")]
    public Input<List<string>?> RelevantFiles { get; set; } = new((List<string>?)null);

    [JsonConstructor]
    public CollectGitHistoryActivity() { }

    /// <summary>
    /// Story 38 (Phase 2) — thin-client DI constructor. No <c>IIntegrationService</c>
    /// and no git token: remote commits are read through the git mediation endpoint
    /// (<c>GET /api/v1/git/{owner}/{repo}/commits</c>) via <see cref="TammaApiClient"/>,
    /// while real git log/blame runs directly against a verified local checkout when
    /// available (Story D15-8).
    /// </summary>
    public CollectGitHistoryActivity(
        ILogger<CollectGitHistoryActivity> logger,
        TammaApiClient apiClient,
        IConfiguration? configuration = null)
    {
        _logger = logger;
        _apiClient = apiClient;
        _configuration = configuration;
    }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var repositoryUrl = RepositoryUrl.Get(context);
        var branchName = BranchName.Get(context);
        var mode = DebugContextMode.Get(context);
        var tenantId = CreateBranchActivity.NormalizeTenant(TenantId.GetOrDefault(context));
        var workspaceRoot = WorkspaceRoot.GetOrDefault(context);
        var relevantFiles = RelevantFiles.GetOrDefault(context);
        var correlationId = context.WorkflowExecutionContext.Id;
        var apiClient = _apiClient ?? context.GetService<TammaApiClient>();
        var configuration = _configuration ?? context.GetService<IConfiguration>();
        var ct = context.CancellationToken;

        var result = await CollectAsync(
            repositoryUrl, branchName, mode, tenantId, workspaceRoot, relevantFiles,
            correlationId, apiClient, configuration, ct).ConfigureAwait(false);

        context.SetResult(result);
    }

    internal async Task<GitHistoryContext> CollectAsync(
        string? repositoryUrl,
        string? branchName,
        string? mode,
        string? tenantId,
        string? workspaceRoot,
        IReadOnlyList<string>? relevantFiles,
        string correlationId,
        TammaApiClient? apiClient,
        IConfiguration? configuration,
        CancellationToken ct)
    {
        var effectiveMode = string.IsNullOrWhiteSpace(mode) ? "RuntimeError" : mode;
        var effectiveConfig = configuration ?? _configuration;
        var effectiveApiClient = apiClient ?? _apiClient;

        _logger?.LogInformation(
            "Collecting git history for {Repository}:{Branch} in mode {Mode}",
            repositoryUrl, branchName, effectiveMode);

        try
        {
            var resolvedWorkspace = DebugWorkspaceReader.ResolveWorkspaceRoot(
                workspaceRoot, repositoryUrl, effectiveConfig, out var explicitlyLocal);

            var reader = new DebugWorkspaceReader(_logger, effectiveConfig);

            // When an explicit local workspace or local repository path is provided,
            // read real git log + real git blame directly from that checkout (fail-closed).
            if (explicitlyLocal && resolvedWorkspace is not null)
            {
                var localResult = await reader.CollectGitHistoryAsync(
                    resolvedWorkspace, branchName, effectiveMode, relevantFiles, ct).ConfigureAwait(false);

                _logger?.LogInformation(
                    "Collected {CommitCount} commits and {BlameCount} blame lines from local git repository",
                    localResult.RecentCommits.Count, localResult.BlameInfo.Count);

                return localResult;
            }

            var result = new GitHistoryContext();

            if (!string.IsNullOrWhiteSpace(repositoryUrl))
            {
                if (effectiveApiClient is null)
                    throw new InvalidOperationException("git mediation client unavailable");

                // For RuntimeError, look at a wider time range
                var since = string.Equals(effectiveMode, "RuntimeError", StringComparison.OrdinalIgnoreCase)
                    ? DateTime.UtcNow.AddDays(-3)
                    : DateTime.UtcNow.AddDays(-1);

                var commitsResponse = await effectiveApiClient.GetCommitsAsync(
                    repositoryUrl, branchName ?? string.Empty, since, correlationId, tenantId, ct)
                    .ConfigureAwait(false);
                if (commitsResponse is null || !commitsResponse.Success)
                    throw new InvalidOperationException(
                        commitsResponse?.FailureReason ?? "git mediation endpoint unavailable");

                var commits = GitMediationMapping.ToCommits(commitsResponse.Commits);

                result.RecentCommits = commits
                    .OrderByDescending(c => c.Timestamp)
                    .Take(DebugWorkspaceReader.DefaultMaxCommits)
                    .Select(c => $"[{DebugWorkspaceReader.ShortSha(c.Sha)}] {c.Timestamp:yyyy-MM-dd HH:mm} {c.Author}: {c.Message}")
                    .ToList();

                // Build diff summary from commits
                var totalAdditions = commits.Sum(c => c.Additions);
                var totalDeletions = commits.Sum(c => c.Deletions);
                var allFiles = commits.SelectMany(c => c.Files).Distinct(StringComparer.Ordinal).ToList();

                result.DiffSummary = $"{commits.Count} commits, " +
                    $"+{totalAdditions}/-{totalDeletions} lines, " +
                    $"{allFiles.Count} files changed: {string.Join(", ", allFiles.Take(10))}";

                // Real git blame only when a verified local checkout is configured — never fabricate
                // simulated blame lines when no local repository is available.
                if (resolvedWorkspace is not null)
                {
                    var blameTargets = new List<string>();
                    if (relevantFiles is not null)
                        blameTargets.AddRange(relevantFiles);
                    blameTargets.AddRange(allFiles);

                    result.BlameInfo = await reader.TryCollectBlameForCheckoutAsync(
                        resolvedWorkspace, branchName, blameTargets, ct).ConfigureAwait(false);
                }
            }
            else if (resolvedWorkspace is not null)
            {
                result = await reader.CollectGitHistoryAsync(
                    resolvedWorkspace, branchName, effectiveMode, relevantFiles, ct).ConfigureAwait(false);
            }

            _logger?.LogInformation(
                "Collected {CommitCount} commits and {BlameCount} blame lines in git history",
                result.RecentCommits.Count, result.BlameInfo.Count);

            return result;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to collect git history");
            return new GitHistoryContext
            {
                DiffSummary = $"Git history collection failed: {ex.Message}"
            };
        }
    }
}
