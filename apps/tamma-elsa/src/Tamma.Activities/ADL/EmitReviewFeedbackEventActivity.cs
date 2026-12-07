using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;

namespace Tamma.Activities.ADL;

/// <summary>
/// Emits a <c>REVIEW_FEEDBACK.*</c> DCB event through the engine event drain. Tags carry
/// <c>repository</c> and <c>prNumber</c> so the review webhook can count a PR's rounds.
/// </summary>
[Activity("Tamma.ADL", "Emit Review Feedback Event",
    "Emit a REVIEW_FEEDBACK.* DCB event for the pr-review-feedback audit trail",
    Kind = ActivityKind.Task)]
public class EmitReviewFeedbackEventActivity : Activity
{
    [Input(Description = "Event type, e.g. REVIEW_FEEDBACK.ROUND.COMPLETED")]
    public Input<string> EventType { get; set; } = default!;

    [Input(Description = "Repository in owner/repo format")]
    public Input<string?> Repository { get; set; } = new((string?)null);

    [Input(Description = "Pull request number")]
    public Input<int> PrNumber { get; set; } = new(0);

    [Input(Description = "Issue number the PR belongs to (0 when unknown)")]
    public Input<int> IssueNumber { get; set; } = new(0);

    [Input(Description = "Tenant id (GUID string)")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "Event data as a dictionary (counts, round, reason)")]
    public Input<IDictionary<string, object?>?> Data { get; set; } = new((IDictionary<string, object?>?)null);

    [JsonConstructor]
    public EmitReviewFeedbackEventActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var logger = context.GetService<ILogger<EmitReviewFeedbackEventActivity>>();
        var evt = BuildTammaEvent(
            EventType.GetOrDefault(context) ?? ReviewFeedbackEvents.RunEscalated,
            Repository.GetOrDefault(context) ?? "",
            PrNumber.GetOrDefault(context),
            IssueNumber.GetOrDefault(context),
            Guid.TryParse(TenantId.GetOrDefault(context), out var t) ? t : null,
            Data.GetOrDefault(context));
        TammaEventEmitter.Emit(context, this, logger, evt);
        await context.CompleteActivityAsync();
    }

    public static TammaEvent BuildTammaEvent(
        string type, string repository, int prNumber, int issueNumber, Guid? tenantId,
        IDictionary<string, object?>? data)
    {
        var tags = new Dictionary<string, object?> { ["repository"] = repository };
        if (prNumber > 0)
        {
            tags["prNumber"] = prNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);
            tags["prId"] = tags["prNumber"];
        }
        if (issueNumber > 0)
        {
            tags["issueNumber"] = issueNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);
            tags["issueId"] = tags["issueNumber"];
        }
        if (tenantId is not null) tags["tenantId"] = tenantId.Value.ToString("D");
        return new TammaEvent
        {
            EventType = type,
            Status = ReviewFeedbackEvents.IsFailureEvent(type) ? "error" : "success",
            Tags = tags,
            Data = data is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(data),
        };
    }
}
