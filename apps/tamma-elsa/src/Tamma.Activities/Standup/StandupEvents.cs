namespace Tamma.Activities.Standup;

/// <summary>
/// Story 41-7 — the <c>STANDUP.*</c> events of the <c>standup-synthesis</c> binding, emitted beside
/// the lifecycle's <c>DOCUMENT.*</c> events and tagged with the repository, the tenant and the window.
/// Status follows <see cref="Documents.EmitDomainLifecycleEventActivity.StatusForEvent"/>: a
/// <c>.FAILED</c> row is an error, <c>.STARTED</c> is started, the rest are successes.
/// </summary>
public static class StandupEvents
{
    /// <summary>A fresh run started (a re-entry does not emit it again).</summary>
    public const string Started = "STANDUP.SYNTHESIS.STARTED";

    /// <summary>The digest was accepted. Data: finding count, blocker count, event count, whether
    /// the window read was cut short.</summary>
    public const string Digest = "STANDUP.SYNTHESIS.DIGEST";

    /// <summary>The window had no events: no digest is written (an empty <c>findings</c> document is
    /// invalid, and a made-up one is noise).</summary>
    public const string Skipped = "STANDUP.SYNTHESIS.SKIPPED";

    /// <summary>Missing input, a failed window read, or a digest that was not accepted.</summary>
    public const string Failed = "STANDUP.SYNTHESIS.FAILED";

    /// <summary>One per blocker flagged in an accepted digest: the owning role, the issue and the
    /// window events it rests on.</summary>
    public const string BlockerFlagged = "STANDUP.BLOCKER.FLAGGED";
}
