namespace Tamma.Activities.Incidents;

/// <summary>
/// Story 41-22 — the incident event family. Each stage binding emits its own four events
/// (started / drafted / accepted / failed) around its document lifecycle; the
/// <c>incident-response</c> run emits the response and rollback events. The documents' own
/// <c>DOCUMENT.*</c> events come from the lifecycle, and a rollback's <c>DEPLOY.ROLLBACK.*</c>
/// events come from <c>emergency-rollback</c>; neither is minted here.
/// </summary>
public static class IncidentEvents
{
    /// <summary>The root-cause <c>Diagnosis</c> stage (<c>incident-diagnosis</c>).</summary>
    public static class Diagnosis
    {
        public const string Started = "INCIDENT.DIAGNOSIS.STARTED";
        public const string Drafted = "INCIDENT.DIAGNOSIS.DRAFTED";
        public const string Accepted = "INCIDENT.DIAGNOSIS.ACCEPTED";
        public const string Failed = "INCIDENT.DIAGNOSIS.FAILED";
    }

    /// <summary>The response <c>Plan</c> stage (<c>incident-response-plan</c>).</summary>
    public static class Plan
    {
        public const string Started = "INCIDENT.PLAN.STARTED";
        public const string Drafted = "INCIDENT.PLAN.DRAFTED";
        public const string Accepted = "INCIDENT.PLAN.ACCEPTED";
        public const string Failed = "INCIDENT.PLAN.FAILED";
    }

    /// <summary>The prose postmortem stage (<c>incident-postmortem</c>).</summary>
    public static class Postmortem
    {
        public const string Started = "INCIDENT.POSTMORTEM.STARTED";
        public const string Drafted = "INCIDENT.POSTMORTEM.DRAFTED";
        public const string Accepted = "INCIDENT.POSTMORTEM.ACCEPTED";
        public const string Failed = "INCIDENT.POSTMORTEM.FAILED";
    }

    /// <summary>The whole run (<c>incident-response</c>).</summary>
    public const string ResponseStarted = "INCIDENT.RESPONSE.STARTED";

    /// <summary>All three documents were accepted. The rollback, if any, is in the data.</summary>
    /// <summary>The postmortem was accepted but the rollback the plan asked for did not happen.</summary>
    public const string ResponseResolvedWithoutRecovery = "INCIDENT.RESPONSE.RESOLVED_WITHOUT_RECOVERY";

    public const string ResponseResolved = "INCIDENT.RESPONSE.RESOLVED";

    /// <summary>A stage ended without an accepted document. Loud.</summary>
    public const string ResponseFailed = "INCIDENT.RESPONSE.FAILED";

    /// <summary>The accepted plan asks for a rollback; <c>emergency-rollback</c> is started.</summary>
    public const string RollbackRequested = "INCIDENT.ROLLBACK.REQUESTED";

    /// <summary>A rollback for this incident already succeeded; no second one is asked for.</summary>
    public const string RollbackSkipped = "INCIDENT.ROLLBACK.SKIPPED";
}
