using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.ADL;

namespace Tamma.Activities.Access;

/// <summary>
/// The human approval wait of the <c>server-access</c> and <c>user-data-access</c>
/// workflows. Suspends on <c>access-approval-{tenant}-{requestId}</c> until a tenant owner or
/// admin answers through <c>POST /api/access/requests/{requestId}/decision</c>. The API
/// derives the approver from the caller and adds the org's member count; the workflow checks
/// the decision (<c>AccessFlows.CheckDecision</c>).
///
/// <para>No timeout: a request waits until a person answers (the access is not open while it
/// waits). The tenant id is folded into the bookmark name, so a caller in another tenant can
/// never resolve it; the request id is a random 128-bit id.</para>
/// </summary>
[Activity("Tamma.Access", "Wait For Access Approval", "Wait for a tenant owner or admin to approve or reject an access request", Kind = ActivityKind.Task)]
[FlowNode("Decided")]
public class WaitForAccessApprovalActivity : Activity
{
    public const string OutcomeDecided = "Decided";

    private readonly ILogger<WaitForAccessApprovalActivity>? _logger;

    [Input(Description = "Access request id (random; bookmark scoping)")]
    public Input<string> RequestId { get; set; } = default!;

    [Input(Description = "Tenant id (bookmark scoping — prevents cross-tenant resume)")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Output(Description = "The decision as given (approve | reject | anything else)")]
    public Output<string?> Decision { get; set; } = default!;

    [Output(Description = "Who decided (server-derived)")]
    public Output<string?> Approver { get; set; } = default!;

    [Output(Description = "The decider's user id (server-derived)")]
    public Output<string?> ApproverUserId { get; set; } = default!;

    [Output(Description = "Members in the tenant when the decision was made")]
    public Output<int> MemberCount { get; set; } = default!;

    [JsonConstructor]
    public WaitForAccessApprovalActivity() { }

    public WaitForAccessApprovalActivity(ILogger<WaitForAccessApprovalActivity> logger) => _logger = logger;

    /// <summary>The one bookmark name both the suspend side and the engine resume endpoint use.</summary>
    public static string BookmarkName(string? tenantId, string? requestId)
        => $"access-approval-{WaitForMergeApprovalActivity.NormalizeSegment(tenantId)}-{WaitForMergeApprovalActivity.NormalizeSegment(requestId)}";

    protected override void Execute(ActivityExecutionContext context)
    {
        var name = BookmarkName(TenantId.GetOrDefault(context), RequestId.Get(context));
        _logger?.LogInformation("Waiting for an access decision on {Bookmark}", name);
        context.CreateBookmark(new CreateBookmarkArgs
        {
            BookmarkName = name,
            Callback = OnDecidedAsync,
            AutoBurn = true,
            IncludeActivityInstanceId = false,
        });
    }

    private async ValueTask OnDecidedAsync(ActivityExecutionContext context)
    {
        var input = context.WorkflowInput;
        context.Set(Decision, Read(input, "decision"));
        context.Set(Approver, Read(input, "approver"));
        context.Set(ApproverUserId, Read(input, "approverUserId"));
        context.Set(MemberCount, int.TryParse(Read(input, "memberCount"), out var n) ? n : 0);
        await context.CompleteActivityWithOutcomesAsync(OutcomeDecided);
    }

    private static string? Read(IDictionary<string, object> input, string key)
        => input.TryGetValue(key, out var v) ? v?.ToString() : null;
}
