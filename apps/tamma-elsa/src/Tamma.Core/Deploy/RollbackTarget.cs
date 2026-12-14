namespace Tamma.Core.Deploy;

/// <summary>One deploy event read back from the DCB stream (tags and data flattened to strings).</summary>
public sealed record DeployHistoryEvent(
    long Sequence,
    string EventId,
    string Type,
    IReadOnlyDictionary<string, string> Tags,
    IReadOnlyDictionary<string, string> Data);

/// <summary>What <see cref="RollbackTarget.Resolve"/> found.</summary>
public sealed record RollbackTargetResolution(
    string Outcome,
    string TargetRef,
    string TargetTag,
    string ResolvedFromEventId,
    string FromRef,
    string Reason)
{
    public bool IsResolved => Outcome == RollbackTarget.OutcomeResolved;
}

/// <summary>
/// Story 41-31 — picks the production release to roll back to, from the deploy history in the
/// DCB stream. Pure and total: no I/O, never throws, never guesses.
///
/// <para><b>Why the event stream and not git tags.</b> A tag records what was cut. A
/// <c>DEPLOY.STAGE.SUCCESS</c> with <c>stage = production</c> records what Tamma actually
/// deployed and confirmed, which is what "known good" means. A tag cut by a run whose
/// production deploy later failed is exactly the release you must not go back to.</para>
///
/// <para><b>What counts as live.</b> The newest of: a production deploy success (its
/// <c>mergeSha</c>), or a rollback success that names its <c>targetRef</c>. Rollbacks recorded
/// before this story carry no target and are ignored.</para>
///
/// <para><b>Known good.</b> A production deploy success, older than the moment the bad release
/// went live, for a different commit, and not later rolled away from by a standalone rollback
/// (a pipeline rollback undoes a deploy that never went live, so it condemns nothing).</para>
/// </summary>
public static class RollbackTarget
{
    public const string OutcomeResolved = "resolved";
    public const string OutcomeNoKnownGood = "no_known_good_release";
    public const string OutcomeQueryFailed = "query_failed";

    /// <summary>The <c>source</c> data field on rollback events: which path rolled back.</summary>
    public const string SourcePipeline = "pipeline";
    public const string SourceStandalone = "standalone";

    // The event types read. Same strings as Tamma.Activities.ADL.DeployEvents (pinned by a test there).
    public const string StageSuccessType = "DEPLOY.STAGE.SUCCESS";
    public const string RollbackSuccessType = "DEPLOY.ROLLBACK.SUCCESS";
    public const string PipelineSuccessType = "DEPLOY.PIPELINE.SUCCESS";

    public const string ProductionStage = "production";

    /// <summary>Which release the rollback leaves.</summary>
    public enum Mode
    {
        /// <summary><c>emergency-rollback</c>: the release running in production is the bad one;
        /// go back to the one before it.</summary>
        LeaveLiveRelease,

        /// <summary><c>deployment-pipeline</c>: a new deploy failed and never went live; go back to
        /// the release that is live.</summary>
        ReturnToLiveRelease,
    }

    /// <summary>A failed history read: its own outcome, never "nothing found" (an unreadable
    /// event store must not look like a fresh repository).</summary>
    public static RollbackTargetResolution QueryFailed(string reason)
        => new(OutcomeQueryFailed, "", "", "", "", "deploy history could not be read: " + reason);

    public static RollbackTargetResolution Resolve(
        IEnumerable<DeployHistoryEvent> history, string repository, string? badRef, Mode mode)
    {
        var events = (history ?? Array.Empty<DeployHistoryEvent>())
            .Where(e => e is not null && SameRepository(Tag(e, "repository"), repository))
            .OrderByDescending(e => e.Sequence)
            .ToList();

        var deploys = events
            .Where(e => e.Type == StageSuccessType
                        && string.Equals(Tag(e, "stage"), ProductionStage, StringComparison.OrdinalIgnoreCase)
                        && Tag(e, "mergeSha").Length > 0)
            .ToList();
        var rollbacks = events
            .Where(e => e.Type == RollbackSuccessType && Data(e, "targetRef").Length > 0)
            .ToList();

        // The live release: the newest deploy success or rollback-with-a-target.
        var liveEvent = deploys.Concat(rollbacks).OrderByDescending(e => e.Sequence).FirstOrDefault();
        var liveRef = liveEvent is null ? "" : LiveRefOf(liveEvent);
        var bad = (badRef ?? "").Trim();

        if (mode == Mode.ReturnToLiveRelease)
        {
            if (liveEvent is null)
                return NoKnownGood(bad, "no production deploy of this repository is recorded");
            if (string.Equals(liveRef, bad, StringComparison.Ordinal))
                return NoKnownGood(bad, "the release running in production is the one that failed");
            // A live release reached by rollback: point at its own deploy event for the audit link.
            var deployOfLive = deploys.FirstOrDefault(d => Tag(d, "mergeSha") == liveRef) ?? liveEvent;
            return Resolved(liveRef, deployOfLive, bad, events);
        }

        // LeaveLiveRelease.
        if (liveEvent is null)
            return NoKnownGood(bad, "no production deploy of this repository is recorded");
        if (bad.Length == 0)
            bad = liveRef;
        else if (!string.Equals(bad, liveRef, StringComparison.Ordinal))
            return NoKnownGood(bad, $"{bad} is not the release running in production ({liveRef})");

        // When the bad release went live (its latest deploy, or the rollback that restored it).
        var anchor = liveEvent.Sequence;

        foreach (var candidate in deploys)
        {
            if (candidate.Sequence >= anchor) continue;
            var sha = Tag(candidate, "mergeSha");
            if (sha == bad) continue;
            var condemned = rollbacks.Any(r =>
                r.Sequence > candidate.Sequence
                && Tag(r, "mergeSha") == sha
                && string.Equals(Data(r, "source"), SourceStandalone, StringComparison.Ordinal));
            if (condemned) continue;
            return Resolved(sha, candidate, bad, events);
        }

        return NoKnownGood(bad, "no earlier production release is known good");
    }

    private static RollbackTargetResolution Resolved(
        string target, DeployHistoryEvent from, string bad, IReadOnlyList<DeployHistoryEvent> events)
    {
        // The release tag the pipeline recorded for this commit, if any (newest first).
        var tag = events
            .Where(e => e.Type == PipelineSuccessType && Tag(e, "mergeSha") == target)
            .Select(e => Data(e, "releaseTag"))
            .FirstOrDefault(t => t.Length > 0) ?? "";
        return new RollbackTargetResolution(OutcomeResolved, target, tag, from.EventId, bad, "");
    }

    private static RollbackTargetResolution NoKnownGood(string bad, string reason)
        => new(OutcomeNoKnownGood, "", "", "", bad, reason);

    private static string LiveRefOf(DeployHistoryEvent e)
        => e.Type == RollbackSuccessType ? Data(e, "targetRef") : Tag(e, "mergeSha");

    private static bool SameRepository(string a, string b)
        => a.Length > 0 && string.Equals(a.Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

    private static string Tag(DeployHistoryEvent e, string key)
        => e.Tags is not null && e.Tags.TryGetValue(key, out var v) ? (v ?? "").Trim() : "";

    private static string Data(DeployHistoryEvent e, string key)
        => e.Data is not null && e.Data.TryGetValue(key, out var v) ? (v ?? "").Trim() : "";
}
