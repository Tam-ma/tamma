using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.ADL;

namespace Tamma.Activities.Db;

/// <summary>
/// The human approval of a <c>db</c> step: the access table said a person decides (staging
/// when the dial is below the key's level, prod normally, or an unreadable gate). Suspends on
/// a bookmark keyed by tenant + repository + issue + approval id (fresh per run and shown in
/// the issue comment, so an answer to an older request can never approve a newer one), and resumes with <c>{decision, feedback, approver}</c> from
/// <c>POST /elsa/api/adl/db-approval/resume</c> (forwarded by Tamma.Api's
/// <c>POST /api/adl/db-approval/resume</c>, owner/admin only).
///
/// <para>No timeout: an undecided step just waits. Anything but <c>approve</c> or
/// <c>reject</c> takes <c>Invalid</c>, never a silent approval.</para>
/// </summary>
[Activity("Tamma.Db", "Wait For Db Approval",
    "Suspend the db flow until a person approves or rejects a database step",
    Kind = ActivityKind.Task)]
[FlowNode(OutcomeApprove, OutcomeReject, OutcomeInvalid)]
public class WaitForDbApprovalActivity : Activity
{
    public const string OutcomeApprove = "Approve";
    public const string OutcomeReject = "Reject";
    public const string OutcomeInvalid = "Invalid";

    [Input(Description = "Repository in owner/repo format")]
    public Input<string?> Repository { get; set; } = new((string?)null);

    [Input(Description = "Issue number the database task belongs to")]
    public Input<int> IssueNumber { get; set; } = new(0);

    [Input(Description = "Tenant id (folded into the bookmark name)")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "This request's approval id (shown in the issue comment)")]
    public Input<string?> ApprovalId { get; set; } = new((string?)null);

    [Output(Description = "approve | reject | invalid")]
    public Output<string?> Decision { get; set; } = default!;

    [Output(Description = "The approver's note")]
    public Output<string?> Feedback { get; set; } = default!;

    [Output(Description = "Who decided (derived server-side by Tamma.Api)")]
    public Output<string?> Approver { get; set; } = default!;

    [JsonConstructor]
    public WaitForDbApprovalActivity() { }

    /// <summary>
    /// The bookmark name both sides compute. The readable part folds characters, so a hash of
    /// the exact repository (case-insensitive) keeps two similar repository names apart.
    /// </summary>
    public static string BookmarkName(string? tenantId, string? repository, int issueNumber, string? approvalId)
    {
        var tenant = WaitForMergeApprovalActivity.NormalizeSegment(tenantId);
        var repo = WaitForMergeApprovalActivity.NormalizeSegment(repository);
        var exact = (repository ?? "").Trim().ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(exact)), 0, 8).ToLowerInvariant();
        var id = WaitForMergeApprovalActivity.NormalizeSegment(approvalId);
        return $"db-approval-{tenant}-{repo}-{issueNumber}-{hash}-{id}";
    }

    /// <summary>Map a decision to an outcome. Unknown or empty is <c>Invalid</c>.</summary>
    public static (string Outcome, string Normalized) Normalize(string? decision)
        => (decision ?? "").Trim().ToLowerInvariant() switch
        {
            "approve" => (OutcomeApprove, "approve"),
            "reject" => (OutcomeReject, "reject"),
            _ => (OutcomeInvalid, "invalid"),
        };

    protected override ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var name = BookmarkName(TenantId.GetOrDefault(context), Repository.GetOrDefault(context), IssueNumber.GetOrDefault(context),
            ApprovalId.GetOrDefault(context));
        context.GetService<ILogger<WaitForDbApprovalActivity>>()?.LogInformation(
            "Waiting for a person to approve a database step ({Bookmark})", name);
        context.CreateBookmark(new CreateBookmarkArgs
        {
            BookmarkName = name,
            Callback = OnDecisionAsync,
            AutoBurn = true,
            IncludeActivityInstanceId = false,
        });
        return ValueTask.CompletedTask;
    }

    private async ValueTask OnDecisionAsync(ActivityExecutionContext context)
    {
        var input = context.WorkflowInput;
        var (outcome, normalized) = Normalize(input.TryGetValue("decision", out var d) ? d?.ToString() : null);
        Decision.Set(context, normalized);
        Feedback.Set(context, input.TryGetValue("feedback", out var f) ? f?.ToString() : null);
        Approver.Set(context, input.TryGetValue("approver", out var a) ? a?.ToString() : null);
        await context.CompleteActivityWithOutcomesAsync(outcome);
    }
}
