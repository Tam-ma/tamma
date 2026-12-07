using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;
using Tamma.Activities.LlmCall;
using Tamma.Core.CodeReview;

namespace Tamma.Activities.ADL;

/// <summary>
/// Is the pull request branch still at the commit the security scan and the review panel
/// judged? Runs when the merge gate opens. (The API checks again right before the merge.)
///
/// <list type="bullet">
///   <item><c>Current</c> — the branch is at the judged commit, or nothing was judged for
///     a commit at all (see <see cref="JudgedHead.NothingJudged"/>); that case is recorded
///     as <see cref="ReviewGateEvents.HeadUnpinned"/>.</item>
///   <item><c>Moved</c> — the branch moved, or the scan and the reviews judged different
///     commits. The results are stale.</item>
///   <item><c>Unknown</c> — the head could not be read. Not treated as current.</item>
/// </list>
/// </summary>
[Activity("Tamma.ADL", "Check Judged Head",
    "Is the PR branch still at the commit the scan and the review judged?",
    Kind = ActivityKind.Task)]
[FlowNode("Current", "Moved", "Unknown")]
public class CheckJudgedHeadActivity : Activity
{
    [Input(Description = "Repository in owner/repo format")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "The pull request branch")]
    public Input<string> BranchName { get; set; } = default!;

    [Input(Description = "The commit the security scan scanned (empty when it produced no report)")]
    public Input<string?> ScannedSha { get; set; } = new((string?)null);

    [Input(Description = "The commit the review panel reviewed (empty when it did not run; 'mixed' when its members differ)")]
    public Input<string?> ReviewedSha { get; set; } = new((string?)null);

    [Input(Description = "Commit judged by final acceptance, if that gate ran")]
    public Input<string?> AcceptedSha { get; set; } = new((string?)null);

    [Input(Description = "Issue number, for the audit event")]
    public Input<int> IssueNumber { get; set; } = new(0);

    [Input(Description = "Pull request number, for the audit event")]
    public Input<int> PrNumber { get; set; } = new(0);

    [Input(Description = "Tenant id (GUID string); empty = single-user/platform")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Output(Description = "current | moved | unknown | nothing_judged")]
    public Output<string?> Status { get; set; } = default!;

    [Output(Description = "The judged commit, when there is exactly one")]
    public Output<string?> JudgedSha { get; set; } = default!;

    [Output(Description = "Plain-language detail")]
    public Output<string?> Detail { get; set; } = default!;

    /// <summary>What the audit row says when the gate opens with nothing judged.</summary>
    public const string NotPinnedDetail =
        "No security scan report and no review names a commit, so the merge is not pinned to a judged commit. "
        + "The person at the merge gate is the only judge of what is merged.";

    [JsonConstructor]
    public CheckJudgedHeadActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var logger = context.GetService<ILogger<CheckJudgedHeadActivity>>();
        var repository = Repository.GetOrDefault(context) ?? "";
        var branch = BranchName.GetOrDefault(context) ?? "";
        var judged = new[] { ScannedSha.GetOrDefault(context), ReviewedSha.GetOrDefault(context), AcceptedSha.GetOrDefault(context) };

        // Nothing judged: no platform read is needed to know there is nothing to go stale.
        var result = JudgedHead.Compare(judged, "unread");
        if (result.Status != JudgedHead.NothingJudged)
        {
            string? head = null;
            try
            {
                var response = await context.GetRequiredService<TammaApiClient>().GetCommitsAsync(
                    repository, branch, since: null, correlationId: context.WorkflowExecutionContext.Id,
                    tenantId: CreateBranchActivity.NormalizeTenant(TenantId.GetOrDefault(context)),
                    ct: context.CancellationToken).ConfigureAwait(false);
                // Commits come newest first: the first one is the head of the branch.
                if (response is { Success: true }) head = response.Commits?.FirstOrDefault()?.Sha;
            }
            catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Could not read the head of {Repository}@{Branch}", repository, branch);
            }
            result = JudgedHead.Compare(judged, head);
        }

        Status.Set(context, result.Status);
        JudgedSha.Set(context, result.JudgedSha);
        Detail.Set(context, result.Detail);
        // Nothing judged: the gate still opens, and the record says the merge is not tied
        // to a judged commit.
        if (result.Status == JudgedHead.NothingJudged)
            TammaEventEmitter.Emit(context, this, logger, EmitReviewGateEventActivity.Build(
                ReviewGateEvents.HeadUnpinned, IssueNumber.GetOrDefault(context), PrNumber.GetOrDefault(context),
                repository, CycleEvents.ParseTenantId(TenantId.GetOrDefault(context)),
                JudgedHead.NothingJudged, NotPinnedDetail, role: null, dataJson: null));
        if (result.Status is JudgedHead.Moved or JudgedHead.Unknown)
            logger?.LogWarning("Judged-head check for {Repository}@{Branch}: {Status} ({Detail})", repository, branch, result.Status, result.Detail);

        await context.CompleteActivityWithOutcomesAsync(result.Status switch
        {
            JudgedHead.Moved => "Moved",
            JudgedHead.Unknown => "Unknown",
            _ => "Current",
        });
    }
}
