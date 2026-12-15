using System.Text.Json;
using System.Text.RegularExpressions;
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

        /// <summary>A rollback for this incident was already asked for and has not ended (it may
        /// still be waiting for approval); no second one was asked for.</summary>
        public const string RollbackPending = "rollback_pending";

        /// <summary>An earlier rollback for this incident was refused (rejected, denied, timed out
        /// or superseded); it is not asked for again.</summary>
        public const string EarlierRollbackRefused = "earlier_rollback_refused";

        /// <summary>An earlier rollback for this incident failed or found no target; it is not
        /// asked for again.</summary>
        public const string EarlierRollbackFailed = "earlier_rollback_failed";

        /// <summary>The deploy history could not be read to check for an earlier rollback, so
        /// none was asked for and the run ended failed.</summary>
        public const string LookupFailed = "rollback_lookup_failed";

        /// <summary>The dispositions this run sets itself (the rest are emergency-rollback's).</summary>
        public static readonly IReadOnlyList<string> Own =
            new[] { None, AlreadyRolledBack, RollbackPending, EarlierRollbackRefused, EarlierRollbackFailed, LookupFailed };
    }

    /// <summary>The run's <c>status</c> output.</summary>
    public static class Status
    {
        /// <summary>The postmortem was accepted and production recovered: no rollback was needed,
        /// or the one asked for happened.</summary>
        public const string Resolved = "resolved";

        /// <summary>The postmortem was accepted, but the rollback the plan asked for did not
        /// happen (refused, failed, still pending, or not found).</summary>
        public const string ResolvedWithoutRecovery = "resolved_without_recovery";

        /// <summary>A stage ended without an accepted document, or the run could not go on.</summary>
        public const string Failed = "failed";
    }

    /// <summary>Where an earlier rollback for this incident is (<see cref="EarlierRollback"/>).</summary>
    public static class EarlierRollbackState
    {
        public const string None = "none";
        public const string RolledBack = "rolled_back";
        public const string Pending = "pending";
        public const string Refused = "refused";
        public const string Failed = "failed";
    }

    /// <summary>The prefix every rollback event shares (emergency-rollback and the pipeline).</summary>
    public const string RollbackEventPrefix = "DEPLOY.ROLLBACK.";

    private const string RollbackFailedType = "DEPLOY.ROLLBACK.FAILED";
    private const string RollbackRejectedType = "DEPLOY.ROLLBACK.REJECTED";
    private const string RollbackTargetUnresolvedType = "DEPLOY.ROLLBACK.TARGET_UNRESOLVED";
    private const string RollbackTargetRefusedType = "DEPLOY.ROLLBACK.TARGET_REFUSED";

    private static readonly Regex PlainStepId = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,31}$", RegexOptions.CultureInvariant);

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

    /// <summary>
    /// The id of the step that asks for the rollback, for the rollback's reason. Only a plain id
    /// (letters, digits, <c>.</c>, <c>_</c>, <c>-</c>; at most 32) is passed on; otherwise the
    /// target itself. The step's description is model-written text and never travels.
    /// </summary>
    public static string RollbackStepId(string? planJson)
    {
        var step = RollbackStep(planJson);
        if (step.Length == 0) return "";
        var colon = step.IndexOf(':');
        var id = colon > 0 ? step[..colon].Trim() : "";
        return PlainStepId.IsMatch(id) ? id : RollbackStepTarget;
    }

    /// <summary>Whether production recovered: no rollback was needed, or it happened.</summary>
    public static bool IsRecovered(string? disposition)
        => disposition is Disposition.None or Disposition.AlreadyRolledBack or EmergencyRollback.Status.RolledBack;

    /// <summary>The run's status from whether the postmortem was accepted and what happened to
    /// the rollback.</summary>
    public static string FinalStatus(bool postmortemAccepted, string? disposition)
        => !postmortemAccepted ? Status.Failed
            : IsRecovered(disposition) ? Status.Resolved
            : Status.ResolvedWithoutRecovery;

    /// <summary>The disposition for an <c>emergency-rollback</c> run that ended with
    /// <paramref name="status"/>. Anything outside its status vocabulary is
    /// <see cref="EmergencyRollback.Status.Failed"/>: an unread result is never a rollback.</summary>
    public static string DispositionFor(string? status)
        => status is not null && EmergencyRollback.Status.All.Contains(status) ? status : EmergencyRollback.Status.Failed;

    /// <summary>The correlation id of the rollback this incident asks for.</summary>
    public static string RollbackCorrelationId(string incidentId) => $"{incidentId}#{RollbackScope}";

    /// <summary>
    /// Where a rollback already asked for this incident is, from the newest
    /// <c>DEPLOY.ROLLBACK.*</c> event carrying <paramref name="correlationId"/>: success →
    /// rolled back; failed or no target → failed; rejected (also denied, timed out, superseded)
    /// → refused; any other (target found, approval asked, approved, started) → still pending.
    /// No such event → <see cref="EarlierRollbackState.None"/>. A re-entered incident must never
    /// ask for a second rollback: it would go one release further back.
    /// </summary>
    public static string EarlierRollback(IEnumerable<DeployHistoryEvent> history, string? correlationId)
    {
        if (string.IsNullOrWhiteSpace(correlationId)) return EarlierRollbackState.None;
        var newest = (history ?? Array.Empty<DeployHistoryEvent>())
            .Where(e => e is not null
                && e.Type.StartsWith(RollbackEventPrefix, StringComparison.Ordinal)
                && e.Data is not null
                && e.Data.TryGetValue("correlationId", out var c)
                && string.Equals(c, correlationId, StringComparison.Ordinal))
            .OrderByDescending(e => e.Sequence)
            .FirstOrDefault();
        return newest?.Type switch
        {
            null => EarlierRollbackState.None,
            RollbackTarget.RollbackSuccessType => EarlierRollbackState.RolledBack,
            RollbackFailedType or RollbackTargetUnresolvedType or RollbackTargetRefusedType => EarlierRollbackState.Failed,
            RollbackRejectedType => EarlierRollbackState.Refused,
            _ => EarlierRollbackState.Pending,
        };
    }

    /// <summary>The run's disposition for an earlier rollback in <paramref name="state"/>.</summary>
    public static string DispositionForEarlier(string state) => state switch
    {
        EarlierRollbackState.RolledBack => Disposition.AlreadyRolledBack,
        EarlierRollbackState.Pending => Disposition.RollbackPending,
        EarlierRollbackState.Refused => Disposition.EarlierRollbackRefused,
        EarlierRollbackState.Failed => Disposition.EarlierRollbackFailed,
        _ => Disposition.None,
    };

    private static string StringProp(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()?.Trim() ?? "" : "";
}
