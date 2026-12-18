namespace Tamma.Activities.Documents;

/// <summary>
/// Story 41-14 — the <c>EXPLORATORY.CHARTER.*</c> events of the <c>exploratory-charter</c>
/// binding, emitted alongside the lifecycle's own <c>DOCUMENT.*</c> events by the shared
/// <see cref="EmitDomainLifecycleEventActivity"/> (status from the suffix: <see cref="Failed"/>
/// is an error row, <see cref="Started"/> a started row).
///
/// <para>The story names <c>.FINDINGS</c> for acceptance. Only the charter ships (the session
/// waits for Epic 42), so nothing here reports session findings: acceptance is
/// <see cref="Accepted"/>.</para>
/// </summary>
public static class ExploratoryCharterEvents
{
    /// <summary>A fresh run began (a re-entry emits nothing).</summary>
    public const string Started = "EXPLORATORY.CHARTER.STARTED";

    /// <summary>The lifecycle produced a valid charter draft; data carries <c>consumedDocumentIds</c>.</summary>
    public const string Drafted = "EXPLORATORY.CHARTER.DRAFTED";

    /// <summary>The charter was accepted.</summary>
    public const string Accepted = "EXPLORATORY.CHARTER.ACCEPTED";

    /// <summary>Error-status terminal: the lifecycle ended without acceptance; the detail names the outcome.</summary>
    public const string Failed = "EXPLORATORY.CHARTER.FAILED";
}
