namespace Tamma.Activities.Documents;

/// <summary>
/// Story 41-19 — the <c>THREAT_MODEL.AUTHORING.*</c> events of the <c>threat-model</c> binding, emitted
/// alongside the lifecycle's own <c>DOCUMENT.*</c> events by the shared
/// <see cref="EmitDomainLifecycleEventActivity"/> (status from the suffix: <see cref="Failed"/>
/// is an error row, <see cref="Started"/> a started row).
///
/// <para>The story names <c>THREATMODEL.STARTED/DRAFTED/ACCEPTED</c>; the event-name rule needs
/// three parts (<c>AGGREGATE.ACTION.STATUS</c>), so they follow <c>TEST_PLAN.AUTHORING.*</c>. The story lists STARTED, DRAFTED and ACCEPTED. <see cref="Failed"/> is added so a run that
/// ends without acceptance (rejected, escalated, expired, or a failed read) is never silent.</para>
/// </summary>
public static class ThreatModelEvents
{
    /// <summary>A fresh run began (a re-entry emits nothing).</summary>
    public const string Started = "THREAT_MODEL.AUTHORING.STARTED";

    /// <summary>
    /// The lifecycle produced a valid threat model; data carries <c>consumedDocumentIds</c>,
    /// <c>threatCount</c> and <c>openHighRiskCount</c>.
    /// </summary>
    public const string Drafted = "THREAT_MODEL.AUTHORING.DRAFTED";

    /// <summary>
    /// The threat model was accepted. When <c>openHighRiskCount</c> is above zero, the accept came
    /// from a person: only a person may accept a model with high or critical risk left.
    /// </summary>
    public const string Accepted = "THREAT_MODEL.AUTHORING.ACCEPTED";

    /// <summary>Error-status terminal: the run ended without acceptance; the detail names why.</summary>
    public const string Failed = "THREAT_MODEL.AUTHORING.FAILED";
}
