using System.Text;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.ADL;
using Tamma.Activities.LlmCall;
using Tamma.Activities.LlmCall.Models;

namespace Tamma.Activities.Review;

/// <summary>
/// Reads a branch's changes through the git-mediation file-changes endpoint and turns the
/// per-file patches into one unified diff for a review prompt. A read that fails, or a
/// platform that returns no patches, yields an empty <see cref="Diff"/>: the review prompt
/// then says it did not see the diff instead of the run failing.
/// </summary>
[Activity(
    "Tamma.Review",
    "Fetch Branch Diff",
    "Read a branch's unified diff for a review prompt",
    Kind = ActivityKind.Task
)]
public class FetchBranchDiffActivity : CodeActivity<string>
{
    /// <summary>The diff text kept for a prompt. Whole files are added until this budget is
    /// used; the files that do not fit are listed by name.</summary>
    public const int MaxDiffChars = 80_000;

    private readonly ILogger<FetchBranchDiffActivity>? _logger;
    private readonly TammaApiClient? _apiClient;

    [Input(Description = "Repository (owner/repo or URL)")]
    public Input<string?> Repository { get; set; } = new((string?)null);

    [Input(Description = "Branch whose changes are read")]
    public Input<string?> Branch { get; set; } = new((string?)null);

    [Input(Description = "Branch the changes are compared to (the PR base); empty = the repository's default branch")]
    public Input<string?> BaseBranch { get; set; } = new((string?)null);

    [Input(Description = "Tenant id (GUID string); empty = platform credentials")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    /// <summary>The unified diff, or empty when it could not be read.</summary>
    [Output(Description = "Unified diff, or empty when it could not be read")]
    public Output<string> Diff { get; set; } = default!;

    [JsonConstructor]
    public FetchBranchDiffActivity() { }

    public FetchBranchDiffActivity(ILogger<FetchBranchDiffActivity> logger, TammaApiClient apiClient)
    {
        _logger = logger;
        _apiClient = apiClient;
    }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var repo = Repository.GetOrDefault(context);
        var branch = Branch.GetOrDefault(context);
        var logger = _logger ?? context.GetService<ILogger<FetchBranchDiffActivity>>();
        var diff = string.Empty;

        if (!string.IsNullOrWhiteSpace(repo) && !string.IsNullOrWhiteSpace(branch))
        {
            try
            {
                var apiClient = _apiClient ?? context.GetRequiredService<TammaApiClient>();
                var response = await apiClient.GetFileChangesAsync(
                    repo, branch, context.WorkflowExecutionContext.Id,
                    CreateBranchActivity.NormalizeTenant(TenantId.GetOrDefault(context)),
                    context.CancellationToken, BaseBranch.GetOrDefault(context)).ConfigureAwait(false);
                if (response is { Success: true })
                    diff = BuildUnifiedDiff(response.FileChanges);
                else
                    logger?.LogWarning("Branch diff unavailable for {Branch}: {Reason}",
                        branch, response?.FailureReason ?? "git mediation endpoint unavailable");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning(ex, "Branch diff read failed for {Branch}", branch);
            }
        }

        Diff.Set(context, diff);
        context.SetResult(diff);
    }

    /// <summary>
    /// One unified diff from per-file patches. Files without a patch (binary, too large, or a
    /// platform that returns none) get a one-line note. Whole files are added until
    /// <paramref name="maxChars"/> is reached; the rest are listed by name under a marker.
    /// Empty when no file carries a patch. Pure.
    /// </summary>
    public static string BuildUnifiedDiff(IReadOnlyList<GitFileChangeDto>? files, int maxChars = MaxDiffChars)
    {
        if (files is null || files.Count == 0 || files.All(f => string.IsNullOrEmpty(f.Patch)))
            return string.Empty;

        var sb = new StringBuilder();
        var omitted = new List<string>();
        foreach (var f in files)
        {
            var block = new StringBuilder();
            block.Append("diff --git a/").Append(f.FilePath).Append(" b/").Append(f.FilePath).Append('\n');
            if (string.IsNullOrEmpty(f.Patch))
            {
                block.Append("(no patch returned for this file: ").Append(f.ChangeType)
                     .Append(", +").Append(f.Additions).Append(" -").Append(f.Deletions).Append(")\n");
            }
            else
            {
                block.Append(f.Patch);
                if (!f.Patch.EndsWith('\n')) block.Append('\n');
            }

            if (omitted.Count > 0 || sb.Length + block.Length > maxChars)
            {
                omitted.Add(f.FilePath);
                continue;
            }
            sb.Append(block);
        }

        if (omitted.Count > 0)
        {
            sb.Append("[diff truncated: ").Append(omitted.Count)
              .Append(" more changed file(s) not shown: ").Append(string.Join(", ", omitted)).Append("]\n");
        }
        return sb.ToString();
    }
}
