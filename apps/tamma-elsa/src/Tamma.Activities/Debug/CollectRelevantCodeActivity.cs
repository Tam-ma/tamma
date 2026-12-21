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
/// Collects relevant code files and recent changes to those files for debugging context,
/// performing real bounded file reads with canonical path containment inside the workspace root.
/// Part of the parallel debug context gathering (Fork).
/// </summary>
[Activity(
    "Tamma.Debug",
    "Collect Relevant Code",
    "Gather code files involved and recent changes",
    Kind = ActivityKind.Task
)]
public class CollectRelevantCodeActivity : CodeActivity<RelevantCode>
{
    private readonly ILogger<CollectRelevantCodeActivity>? _logger;
    private readonly TammaApiClient? _apiClient;
    private readonly IConfiguration? _configuration;

    /// <summary>Files involved in the error (supports file, file:line, or file:start-end)</summary>
    [Input(Description = "Files involved in the error (optional)")]
    public Input<List<string>?> RelevantFiles { get; set; } = default!;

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

    /// <summary>Optional local workspace root for real bounded file reads</summary>
    [Input(Description = "Optional local workspace root for real bounded file reads")]
    public Input<string?> WorkspaceRoot { get; set; } = new((string?)null);

    /// <summary>Maximum lines to read per file snippet (clamped 1..200, default 100)</summary>
    [Input(Description = "Maximum lines per code snippet (default 100, hard cap 200)")]
    public Input<int> MaxLinesPerFile { get; set; } = new(DebugWorkspaceReader.DefaultMaxLinesPerFile);

    [JsonConstructor]
    public CollectRelevantCodeActivity() { }

    /// <summary>
    /// Story 38 (Phase 2) — thin-client DI constructor. No <c>IIntegrationService</c>
    /// and no git token: remote branch file changes are read through the git mediation endpoint
    /// (<c>GET /api/v1/git/{owner}/{repo}/file-changes</c>) via <see cref="TammaApiClient"/>,
    /// while file contents are read directly from a verified local workspace with canonical
    /// path containment and bounded line ranges (Story D15-8).
    /// </summary>
    public CollectRelevantCodeActivity(
        ILogger<CollectRelevantCodeActivity> logger,
        TammaApiClient apiClient,
        IConfiguration? configuration = null)
    {
        _logger = logger;
        _apiClient = apiClient;
        _configuration = configuration;
    }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var relevantFiles = RelevantFiles.Get(context) ?? new List<string>();
        var repositoryUrl = RepositoryUrl.Get(context);
        var branchName = BranchName.Get(context);
        var mode = DebugContextMode.Get(context);
        var tenantId = CreateBranchActivity.NormalizeTenant(TenantId.GetOrDefault(context));
        var workspaceRoot = WorkspaceRoot.GetOrDefault(context);
        var maxLines = MaxLinesPerFile.GetOrDefault(context);
        var correlationId = context.WorkflowExecutionContext.Id;
        var apiClient = _apiClient ?? context.GetService<TammaApiClient>();
        var configuration = _configuration ?? context.GetService<IConfiguration>();
        var ct = context.CancellationToken;

        var result = await CollectAsync(
            relevantFiles, repositoryUrl, branchName, mode, tenantId, workspaceRoot, maxLines,
            correlationId, apiClient, configuration, ct).ConfigureAwait(false);

        context.SetResult(result);
    }

    internal async Task<RelevantCode> CollectAsync(
        IReadOnlyList<string>? relevantFiles,
        string? repositoryUrl,
        string? branchName,
        string? mode,
        string? tenantId,
        string? workspaceRoot,
        int maxLinesPerFile,
        string correlationId,
        TammaApiClient? apiClient,
        IConfiguration? configuration,
        CancellationToken ct)
    {
        var requestedFiles = relevantFiles?.Where(f => !string.IsNullOrWhiteSpace(f)).ToList()
            ?? new List<string>();
        var effectiveMode = string.IsNullOrWhiteSpace(mode) ? "RuntimeError" : mode;
        var effectiveConfig = configuration ?? _configuration;
        var effectiveApiClient = apiClient ?? _apiClient;

        _logger?.LogInformation(
            "Collecting relevant code for {FileCount} files in mode {Mode}",
            requestedFiles.Count, effectiveMode);

        try
        {
            var resolvedWorkspace = DebugWorkspaceReader.ResolveWorkspaceRoot(
                workspaceRoot, repositoryUrl, effectiveConfig, out var explicitlyLocal);

            var reader = new DebugWorkspaceReader(_logger, effectiveConfig);

            // When an explicit local workspace or local repository path is provided,
            // perform real bounded file reads directly with canonical path containment.
            if (explicitlyLocal && resolvedWorkspace is not null)
            {
                var localResult = await reader.CollectRelevantCodeAsync(
                    resolvedWorkspace, branchName, effectiveMode, requestedFiles,
                    preloadedRecentChanges: null, maxLinesPerFile, ct).ConfigureAwait(false);

                _logger?.LogInformation(
                    "Collected {FileCount} relevant files, {SnippetCount} real snippets, {ChangeCount} recent changes",
                    localResult.FilePaths.Count, localResult.Snippets.Count, localResult.RecentChanges.Count);

                return localResult;
            }

            var candidateFiles = new List<string>(requestedFiles);
            var recentChanges = new List<string>();

            // Get file changes from the branch via git mediation when targeting a remote repository.
            if (!string.IsNullOrWhiteSpace(repositoryUrl))
            {
                if (effectiveApiClient is null)
                    throw new InvalidOperationException("git mediation client unavailable");

                var fileChangesResponse = await effectiveApiClient.GetFileChangesAsync(
                    repositoryUrl, branchName ?? string.Empty, correlationId, tenantId, ct)
                    .ConfigureAwait(false);
                if (fileChangesResponse is null || !fileChangesResponse.Success)
                    throw new InvalidOperationException(
                        fileChangesResponse?.FailureReason ?? "git mediation endpoint unavailable");

                var fileChanges = GitMediationMapping.ToFileChanges(fileChangesResponse.FileChanges);

                foreach (var change in fileChanges)
                {
                    if (!candidateFiles.Contains(change.FilePath, StringComparer.OrdinalIgnoreCase))
                        candidateFiles.Add(change.FilePath);

                    recentChanges.Add(
                        $"{change.ChangeType}: {change.FilePath} (+{change.Additions}/-{change.Deletions})");
                }
            }

            // If a local workspace is configured, perform real bounded file reads (never placeholder snippets).
            if (resolvedWorkspace is not null)
            {
                var localResult = await reader.CollectRelevantCodeAsync(
                    resolvedWorkspace, branchName, effectiveMode, candidateFiles,
                    preloadedRecentChanges: recentChanges, maxLinesPerFile, ct).ConfigureAwait(false);

                _logger?.LogInformation(
                    "Collected {FileCount} relevant files, {SnippetCount} real snippets, {ChangeCount} recent changes",
                    localResult.FilePaths.Count, localResult.Snippets.Count, localResult.RecentChanges.Count);

                return localResult;
            }

            // No local workspace available: return sanitized file paths and real recent changes only.
            // Never fabricate placeholder snippets.
            var sanitizedPaths = candidateFiles
                .Select(DebugWorkspaceReader.ParseFileSpec)
                .Select(s => s.RawPath.Replace('\\', '/'))
                .Where(IsSafeRemoteRelativePath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (string.Equals(effectiveMode, "TddFailure", StringComparison.OrdinalIgnoreCase))
            {
                sanitizedPaths = sanitizedPaths
                    .OrderBy(f => f.Contains("test", StringComparison.OrdinalIgnoreCase)
                        || f.Contains("spec", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                    .ToList();
            }

            var remoteOnly = new RelevantCode
            {
                FilePaths = sanitizedPaths,
                RecentChanges = recentChanges
            };

            _logger?.LogInformation(
                "Collected {FileCount} relevant files, {ChangeCount} recent changes (no local workspace for snippet reads)",
                remoteOnly.FilePaths.Count, remoteOnly.RecentChanges.Count);

            return remoteOnly;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to collect relevant code");
            return new RelevantCode();
        }
    }

    private static bool IsSafeRemoteRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)
            || path.StartsWith('/')
            || Path.IsPathRooted(path)
            || string.Equals(path, ".git", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(".git/", StringComparison.OrdinalIgnoreCase)
            || Tamma.Core.Security.SecretPaths.IsSecret(path))
        {
            return false;
        }

        foreach (var ch in path)
        {
            if (ch < 0x20 || ch == 0x7f)
                return false;
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s == ".." || string.Equals(s, ".git", StringComparison.OrdinalIgnoreCase)))
            return false;

        return true;
    }
}
