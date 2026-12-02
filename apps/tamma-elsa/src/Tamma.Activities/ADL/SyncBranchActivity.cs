using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Tamma.Activities.LlmCall;
using Tamma.Activities.LlmCall.Models;
using Tamma.Core.BranchSync;

namespace Tamma.Activities.ADL;

/// <summary>
/// branch-sync — asks the API to bring a pull request's branch up to date with its base
/// (<c>POST /api/v1/git/{owner}/{repo}/pull-requests/{n}/sync</c>).
///
/// <list type="bullet">
///   <item><c>UpToDate</c> — nothing to do (clean, unknown, or behind without the merge needing it).</item>
///   <item><c>Updated</c> — the platform merged (or rebased onto) the base; the branch changed.</item>
///   <item><c>Conflict</c> — the branch conflicts with its base; an agent must resolve it.</item>
///   <item><c>Error</c> — anything else (no answer, not open, unsupported platform). Fail closed.</item>
/// </list>
/// The API writes the <c>GIT.BRANCH_SYNC.*</c> audit event.
/// </summary>
[Activity("Tamma.ADL", "Sync Branch From Base",
    "Bring a pull request's branch up to date with its base, or report a conflict",
    Kind = ActivityKind.Task)]
[FlowNode("UpToDate", "Updated", "Conflict", "Error")]
public class SyncBranchActivity : Activity
{
    private readonly TammaApiClient? _apiClient;

    [Input(Description = "Repository in owner/repo format")]
    public Input<string> Repository { get; set; } = default!;

    public Input<string?> BaseBranch { get; set; } = new((string?)null);

    public Input<string?> BranchName { get; set; } = new((string?)null);

    [Input(Description = "Pull request number")]
    public Input<int> PrNumber { get; set; } = default!;

    [Input(Description = "Only act on a conflict; leave a branch that is merely behind alone (the base-push path)")]
    public Input<bool> ConflictsOnly { get; set; } = new(false);

    [Input(Description = "Tenant id (GUID string); empty = single-user/platform")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Output(Description = "The platform's mergeable state the sync decided on")]
    public Output<string?> MergeableState { get; set; } = default!;

    [Output(Description = "merge or rebase, when the branch was updated")]
    public Output<string?> Method { get; set; } = default!;

    [Output(Description = "Why the sync failed (Error outcome)")]
    public Output<string?> Error { get; set; } = default!;

    [JsonConstructor]
    public SyncBranchActivity() { }

    public SyncBranchActivity(TammaApiClient? apiClient) => _apiClient = apiClient;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var apiClient = _apiClient ?? context.GetRequiredService<TammaApiClient>();
        var response = await apiClient.SyncPullRequestBranchAsync(
                Repository.Get(context) ?? "",
                PrNumber.Get(context),
                new GitSyncBranchRequest
                {
                    BaseBranch = BaseBranch.GetOrDefault(context),
                    BranchName = BranchName.GetOrDefault(context),
                    ConflictsOnly = ConflictsOnly.GetOrDefault(context),
                    CorrelationId = context.WorkflowExecutionContext.Id,
                },
                CreateBranchActivity.NormalizeTenant(TenantId.GetOrDefault(context)),
                context.CancellationToken)
            .ConfigureAwait(false);

        var (outcome, error) = MapResponse(response);
        MergeableState.Set(context, response?.MergeableState);
        Method.Set(context, response?.AppliedMergeStrategy);
        Error.Set(context, error);
        await context.CompleteActivityWithOutcomesAsync(outcome);
    }

    /// <summary>The flow outcome for an API answer. Only the three known success outcomes
    /// pass; anything else (null, failure, an outcome this build does not know) is Error.</summary>
    public static (string Outcome, string? Error) MapResponse(GitCallResponse? response)
    {
        if (response is null) return ("Error", "git mediation endpoint unavailable");
        if (!response.Success)
            return ("Error", $"{response.FailureCode ?? "unknown"}: {response.FailureReason ?? "branch sync failed"}");
        return response.Outcome switch
        {
            BranchSyncDecision.UpToDate => ("UpToDate", null),
            BranchSyncDecision.Updated => ("Updated", null),
            BranchSyncDecision.Conflict => ("Conflict", null),
            _ => ("Error", $"unknown branch sync outcome '{response.Outcome}'"),
        };
    }
}
