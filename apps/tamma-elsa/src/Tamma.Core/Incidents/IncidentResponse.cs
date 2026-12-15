using System.Text.Json;
using Tamma.Core.Deploy;

namespace Tamma.Core.Incidents;

/// <summary>
/// Story 41-22 — the incident-response rules that need no workflow engine.
///
/// <para>The response <see cref="Documents.Types.Plan"/> names, in each step's <c>files</c>, the
/// thing the step acts on: a repository path, a runbook, or an <c>ops://</c> target. A step whose
/// target is <see cref="RollbackStepTarget"/> asks for a production rollback. The incident run does
/// not roll back itself: it starts <c>emergency-rollback</c> (Story 41-31), which always waits
/// for a tenant owner or admin.</para>
/// </summary>
public static class IncidentResponse
{
    /// <summary>The plan-step target that asks for a production rollback.</summary>
    public const string RollbackStepTarget = "ops://deploy/rollback";

    /// <summary>The issue-id scope of the rollback this incident asks for; also the
    /// <c>correlationId</c> the rollback's events carry.</summary>
    public const string RollbackScope = "incident-rollback";

    /// <summary>The <c>rollbackDisposition</c> output: <see cref="Disposition.None"/>,
    /// <see cref="Disposition.AlreadyRolledBack"/>, or the <c>emergency-rollback</c> run's own
    /// status (<see cref="EmergencyRollback.Status"/>).</summary>
    public static class Disposition
    {
        /// <summary>The accepted plan asks for no rollback.</summary>
        public const string None = "none";

        /// <summary>A rollback for this incident already succeeded (a re-entered run); no second
        /// one was asked for.</summary>
        public const string AlreadyRolledBack = "already_rolled_back";
    }

    /// <summary>Whether any step of the plan targets <see cref="RollbackStepTarget"/>. A plan that
    /// cannot be read asks for nothing: a rollback is destructive, and the plan was already
    /// validated and accepted before this is asked.</summary>
    public static bool PlanRequestsRollback(string? planJson) => RollbackStep(planJson).Length > 0;

    /// <summary>"<c>id: description</c>" of the first step that targets <see cref="RollbackStepTarget"/>,
    /// or empty.</summary>
    public static string RollbackStep(string? planJson)
    {
        if (string.IsNullOrWhiteSpace(planJson)) return "";
        try
        {
            using var doc = JsonDocument.Parse(planJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("tasks", out var tasks)
                || tasks.ValueKind != JsonValueKind.Array)
                return "";
            foreach (var task in tasks.EnumerateArray())
            {
                if (task.ValueKind != JsonValueKind.Object
                    || !task.TryGetProperty("files", out var files)
                    || files.ValueKind != JsonValueKind.Array)
                    continue;
                var asks = files.EnumerateArray().Any(f => f.ValueKind == JsonValueKind.String
                    && string.Equals(f.GetString()?.Trim(), RollbackStepTarget, StringComparison.OrdinalIgnoreCase));
                if (!asks) continue;
                var id = StringProp(task, "id");
                var description = StringProp(task, "description");
                var step = id.Length > 0 ? $"{id}: {description}" : description;
                return step.Length > 0 ? step : RollbackStepTarget;
            }
            return "";
        }
        catch (JsonException)
        {
            return "";
        }
    }

    /// <summary>The disposition for an <c>emergency-rollback</c> run that ended with
    /// <paramref name="status"/>. Anything outside its status vocabulary is
    /// <see cref="EmergencyRollback.Status.Failed"/>: an unread result is never a rollback.</summary>
    public static string DispositionFor(string? status)
        => status is not null && EmergencyRollback.Status.All.Contains(status) ? status : EmergencyRollback.Status.Failed;

    /// <summary>The correlation id of the rollback this incident asks for.</summary>
    public static string RollbackCorrelationId(string incidentId) => $"{incidentId}#{RollbackScope}";

    /// <summary>Whether the deploy history already holds a successful rollback carrying
    /// <paramref name="correlationId"/>, so a re-entered incident does not ask for another.</summary>
    public static bool HasRolledBack(IEnumerable<DeployHistoryEvent> history, string? correlationId)
    {
        if (string.IsNullOrWhiteSpace(correlationId)) return false;
        return history.Any(e => e.Type == Deploy.RollbackTarget.RollbackSuccessType
            && e.Data.TryGetValue("correlationId", out var c)
            && string.Equals(c, correlationId, StringComparison.Ordinal));
    }

    private static string StringProp(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()?.Trim() ?? "" : "";
}
