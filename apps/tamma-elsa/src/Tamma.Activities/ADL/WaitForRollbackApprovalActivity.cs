using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Tamma.Activities.ADL;

/// <summary>
/// Story 41-31 — <c>emergency-rollback</c>'s human gate: suspends until a tenant owner or admin
/// approves or rejects rolling production back, or until the approval window ends.
///
/// <para><b>Bounded.</b> The window is a durable timer (an EF-persisted Delay bookmark that Elsa
/// re-arms after a restart), default <see cref="DefaultTimeoutMinutes"/>. When it ends the
/// activity takes <see cref="OutcomeTimedOut"/> and nothing is rolled back: the target was
/// chosen from the history at the start, and an emergency decision taken much later should be
/// started again so the target is chosen again.</para>
///
/// <para><b>Fail closed.</b> Only the decision <c>approve</c> approves. Anything else, including
/// an empty or unknown decision, takes <see cref="OutcomeReject"/>.</para>
///
/// <para>The bookmark folds in the tenant: <c>adl-rollback-approval-{tenant}-{approvalId}</c>, so
/// a caller can only answer a rollback in its own tenant. The engine route
/// <c>POST /elsa/api/adl/rollback-approval/resume</c> resumes it.</para>
/// </summary>
[Activity("Tamma.ADL", "Wait For Rollback Approval",
    "Wait for a person to approve or reject an emergency production rollback, with a time limit", Kind = ActivityKind.Task)]
[FlowNode(OutcomeApprove, OutcomeReject, OutcomeTimedOut)]
public class WaitForRollbackApprovalActivity : Activity
{
    public const string OutcomeApprove = "Approve";
    public const string OutcomeReject = "Reject";
    public const string OutcomeTimedOut = "TimedOut";

    public const string DecisionApprove = "approve";
    public const string DecisionReject = "reject";
    public const string DecisionTimedOut = "timed_out";

    /// <summary>Configuration key for the approval window, in minutes.</summary>
    public const string TimeoutConfigKey = "Deployment:RollbackApprovalTimeoutMinutes";

    /// <summary>Two hours: long enough to reach a person, short enough that the target chosen at
    /// the start is still the right one.</summary>
    public const int DefaultTimeoutMinutes = 120;

    /// <summary>The bookmark prefix (also the canonical-gate key).</summary>
    public const string Gate = "adl-rollback-approval";

    private readonly ILogger<WaitForRollbackApprovalActivity>? _logger;

    [Input(Description = "Approval id (the run's instance id; it names the bookmark)")]
    public Input<string> ApprovalId { get; set; } = default!;

    [Input(Description = "Tenant id (folded into the bookmark name)")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Output(Description = "approve | reject | timed_out")]
    public Output<string?> Decision { get; set; } = default!;

    [Output(Description = "Who answered (server-derived by the API)")]
    public Output<string?> Approver { get; set; } = default!;

    [Output(Description = "Optional note from the person who answered")]
    public Output<string?> Feedback { get; set; } = default!;

    [JsonConstructor]
    public WaitForRollbackApprovalActivity() { }

    public WaitForRollbackApprovalActivity(ILogger<WaitForRollbackApprovalActivity> logger) => _logger = logger;

    public static string BookmarkName(string? tenantId, string? approvalId)
        => $"{Gate}-{WaitForMergeApprovalActivity.NormalizeSegment(tenantId)}-{WaitForMergeApprovalActivity.NormalizeSegment(approvalId)}";

    /// <summary>The window in minutes: the configured value, never below one minute.</summary>
    public static int ResolveTimeoutMinutes(int? configured) => Math.Max(1, configured ?? DefaultTimeoutMinutes);

    /// <summary>Only an explicit <c>approve</c> approves.</summary>
    public static (string Outcome, string Decision) Normalize(string? decision)
        => string.Equals(decision?.Trim(), DecisionApprove, StringComparison.OrdinalIgnoreCase)
            ? (OutcomeApprove, DecisionApprove)
            : (OutcomeReject, DecisionReject);

    protected override void Execute(ActivityExecutionContext context)
    {
        var name = BookmarkName(TenantId.GetOrDefault(context), ApprovalId.Get(context));
        context.CreateBookmark(new CreateBookmarkArgs
        {
            BookmarkName = name,
            Callback = OnDecidedAsync,
            AutoBurn = true,
            IncludeActivityInstanceId = false,
        });

        var minutes = ResolveTimeoutMinutes(context.GetService<IConfiguration>()?.GetValue<int?>(TimeoutConfigKey));
        context.DelayFor(TimeSpan.FromMinutes(minutes), OnTimeoutAsync);
        _logger?.LogInformation("Waiting for a rollback decision on {Bookmark}; window {Minutes} min", name, minutes);
    }

    private async ValueTask OnTimeoutAsync(ActivityExecutionContext context)
    {
        context.Set(Decision, DecisionTimedOut);
        context.Set(Approver, (string?)null);
        context.Set(Feedback, "nobody approved the rollback within the approval window");
        _logger?.LogWarning("Rollback approval window ended with no decision; nothing is rolled back");
        await context.CompleteActivityWithOutcomesAsync(OutcomeTimedOut);
    }

    private async ValueTask OnDecidedAsync(ActivityExecutionContext context)
    {
        var input = context.WorkflowInput;
        var (outcome, decision) = Normalize(Read(input, "decision"));
        context.Set(Decision, decision);
        context.Set(Approver, Read(input, "approver"));
        context.Set(Feedback, Read(input, "feedback"));
        await context.CompleteActivityWithOutcomesAsync(outcome);
    }

    private static string? Read(IDictionary<string, object> input, string key)
        => input.TryGetValue(key, out var v) ? v?.ToString() : null;
}
