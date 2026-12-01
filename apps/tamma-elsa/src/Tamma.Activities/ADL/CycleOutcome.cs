using System.Security.Cryptography;
using System.Text;
using Elsa.Workflows;
using Tamma.Activities.Core;

namespace Tamma.Activities.ADL;

/// <summary>
/// Builds the single terminal-outcome row for a cycle attempt (<see cref="CycleEvents.OutcomeRecorded"/>).
/// One row per tenant + workflow instance: the event id is derived from both, and the
/// engine-events append is idempotent on id, so a second writer (the finished notification
/// and the orphan sweep, or a retried flush) never adds a second row.
/// </summary>
public static class CycleOutcome
{
    public const string Cancelled = "cancelled";
    public const string Faulted = "faulted";
    public const string Unreported = "unreported";

    /// <summary>The attempt's outcome: cancelled / faulted from the instance status, else the reason the cycle reported.</summary>
    public static string Classify(WorkflowSubStatus subStatus, string? reportedReason) => subStatus switch
    {
        WorkflowSubStatus.Cancelled => Cancelled,
        WorkflowSubStatus.Faulted => Faulted,
        _ => string.IsNullOrWhiteSpace(reportedReason) ? Unreported : reportedReason.Trim(),
    };

    /// <summary>Whether <paramref name="outcome"/> is a failure (recorded with error status).</summary>
    public static bool IsFailure(string outcome)
        => outcome is "error" or Faulted or Cancelled or Unreported;

    /// <summary>Deterministic event id for (tenant, instance).</summary>
    public static Guid EventId(Guid? tenantId, string workflowInstanceId)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{CycleEvents.OutcomeRecorded}|{tenantId?.ToString("D") ?? "platform"}|{workflowInstanceId}"));
        var g = new byte[16];
        Array.Copy(bytes, g, 16);
        g[7] = (byte)((g[7] & 0x0F) | 0x50); // version 5-style (name-based)
        g[8] = (byte)((g[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(g);
    }

    /// <summary>
    /// The terminal-outcome event. Loud (error) only for failures — <c>error</c>, a fault, a
    /// cancellation, or an end that reported nothing. A hand-off to a person (needsHuman), a
    /// deferral, a split or a partial delivery is a legitimate end, not an error.
    /// </summary>
    public static TammaEvent Build(
        int issueNumber, string? repository, Guid? tenantId, string workflowInstanceId,
        string outcome, string? detail = null)
    {
        var evt = EmitCycleEventActivity.BuildTammaEvent(
            CycleEvents.OutcomeRecorded, issueNumber, repository, tenantId, stepId: null, errorDetail: detail);
        evt.Id = EventId(tenantId, workflowInstanceId);
        evt.WorkflowInstanceId = workflowInstanceId;
        evt.Status = IsFailure(outcome) ? "error" : "success";
        evt.Data["outcome"] = outcome;
        evt.Data["attempt"] = workflowInstanceId;
        evt.Tags ??= new Dictionary<string, object?>();
        evt.Tags["outcome"] = outcome;
        evt.Tags["workflowInstanceId"] = workflowInstanceId;
        return evt;
    }
}
