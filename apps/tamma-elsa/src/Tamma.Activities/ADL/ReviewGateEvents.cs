using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;

namespace Tamma.Activities.ADL;

/// <summary>
/// Audit events of the two pull-request gates that run before the human merge gate: the
/// code review panel and the security scan.
/// </summary>
public static class ReviewGateEvents
{
    /// <summary>One panel member's review finished (its verdict, or why there is none).</summary>
    public const string MemberReviewed = "CODE_REVIEW.MEMBER.REVIEWED";

    /// <summary>The panel finished: approve, request_changes or unreadable.</summary>
    public const string PanelCompleted = "CODE_REVIEW.PANEL.COMPLETED";

    /// <summary>The platform cannot run a read-only review; the panel did not run.</summary>
    public const string PanelSkipped = "CODE_REVIEW.PANEL.SKIPPED";

    /// <summary>The base branch's Tamma runner is too old to review or scan; a person upgrades it.</summary>
    public const string RunnerOutdated = "REVIEW_GATES.RUNNER.OUTDATED";

    /// <summary>The branch moved after the scan and review, so their results are stale. Nothing was merged.</summary>
    public const string HeadMoved = "REVIEW_GATES.HEAD.MOVED";

    /// <summary>
    /// The merge gate opened with no scan or review result for a commit, so the merge is
    /// not tied to a judged commit. The person at the gate is the only judge.
    /// </summary>
    public const string HeadUnpinned = "REVIEW_GATES.HEAD.UNPINNED";

    public const string ScanPassed = "SECURITY.SCAN.PASSED";
    public const string ScanBlocked = "SECURITY.SCAN.BLOCKED";

    /// <summary>The scan did not produce a usable result. Not passed.</summary>
    public const string ScanUnavailable = "SECURITY.SCAN.UNAVAILABLE";

    public static string ForScanStatus(string? status) => status switch
    {
        Tamma.Core.Security.SecurityScanGate.Passed => ScanPassed,
        Tamma.Core.Security.SecurityScanGate.Blocked => ScanBlocked,
        _ => ScanUnavailable,
    };

    /// <summary>A block, a missing scan and an unreadable panel are loud (error-status) rows.</summary>
    public static string StatusFor(string type, string? outcome) => type switch
    {
        ScanBlocked or ScanUnavailable or RunnerOutdated or HeadMoved => "error",
        AcceptanceEvents.CriteriaMissing or AcceptanceEvents.VerifiedFailed or AcceptanceEvents.RecordedFailed => "error",
        AcceptanceEvents.SplitParentCloseFailed or AcceptanceEvents.SplitParentError => "error",
        PanelCompleted or MemberReviewed when outcome is not ("approve" or "request_changes") => "error",
        _ => "success",
    };
}

/// <summary>Emits one <see cref="ReviewGateEvents"/> row through the engine event drain.</summary>
[Activity("Tamma.ADL", "Emit Review Gate Event",
    "Emit a CODE_REVIEW.* or SECURITY.SCAN.* audit event", Kind = ActivityKind.Task)]
public class EmitReviewGateEventActivity : Activity
{
    [Input(Description = "Event type (ReviewGateEvents)")]
    public Input<string> EventType { get; set; } = default!;

    [Input(Description = "Issue number")]
    public Input<int> IssueNumber { get; set; } = new(0);

    [Input(Description = "Pull request number")]
    public Input<int> PrNumber { get; set; } = new(0);

    [Input(Description = "Repository in owner/repo format")]
    public Input<string?> Repository { get; set; } = new((string?)null);

    [Input(Description = "Tenant id")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "Outcome: a verdict, a scan status, or the skip reason code")]
    public Input<string?> Outcome { get; set; } = new((string?)null);

    [Input(Description = "Plain-language detail (never a secret)")]
    public Input<string?> Detail { get; set; } = new((string?)null);

    [Input(Description = "Reviewer role, on a member event")]
    public Input<string?> Role { get; set; } = new((string?)null);

    [Input(Description = "Extra data as a JSON object (optional)")]
    public Input<string?> DataJson { get; set; } = new((string?)null);

    [JsonConstructor]
    public EmitReviewGateEventActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var evt = Build(
            EventType.GetOrDefault(context) ?? ReviewGateEvents.PanelCompleted,
            IssueNumber.GetOrDefault(context), PrNumber.GetOrDefault(context),
            Repository.GetOrDefault(context), CycleEvents.ParseTenantId(TenantId.GetOrDefault(context)),
            Outcome.GetOrDefault(context), Detail.GetOrDefault(context), Role.GetOrDefault(context),
            DataJson.GetOrDefault(context));
        TammaEventEmitter.Emit(context, this, context.GetService<ILogger<EmitReviewGateEventActivity>>(), evt);
        await context.CompleteActivityAsync();
    }

    public const int MaxDetailChars = 4000;

    /// <summary>Pure mapping to the engine event (exposed for tests).</summary>
    public static TammaEvent Build(
        string type, int issueNumber, int prNumber, string? repository, Guid? tenantId,
        string? outcome, string? detail, string? role, string? dataJson)
    {
        var tags = new Dictionary<string, object?>();
        if (issueNumber > 0)
        {
            tags["issueId"] = issueNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);
            tags["issueNumber"] = issueNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        if (prNumber > 0) tags["prId"] = prNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(repository)) tags["repository"] = repository;
        if (tenantId is not null) tags["tenantId"] = tenantId.Value.ToString("D");
        if (!string.IsNullOrWhiteSpace(role)) tags["role"] = role;

        var data = new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(dataJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(dataJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    foreach (var p in doc.RootElement.EnumerateObject())
                        data[p.Name] = p.Value.Clone();
            }
            catch (JsonException)
            {
                // Extra data is optional; the outcome and detail below are the record.
            }
        }
        if (prNumber > 0) data["prNumber"] = prNumber;
        if (!string.IsNullOrWhiteSpace(outcome)) data["outcome"] = outcome;
        if (!string.IsNullOrWhiteSpace(role)) data["role"] = role;
        if (!string.IsNullOrWhiteSpace(detail))
            data["detail"] = detail.Length <= MaxDetailChars ? detail : detail[..MaxDetailChars];

        return new TammaEvent
        {
            EventType = type,
            Status = ReviewGateEvents.StatusFor(type, outcome),
            Tags = tags,
            Data = data,
        };
    }
}
