namespace Tamma.Core.Deploy;

/// <summary>One deploy event read back from the DCB stream (tags and data flattened to strings).</summary>
public sealed record DeployHistoryEvent(
    long Sequence,
    string EventId,
    string Type,
    IReadOnlyDictionary<string, string> Tags,
    IReadOnlyDictionary<string, string> Data);

/// <summary>
/// The deploy history as read back. <see cref="Horizon"/> is set when the read stopped before
/// the start of the stream: only events at or after it are complete across every event type, so
/// only those may be trusted (an older deploy could have a rollback that was not read).
/// </summary>
public sealed record DeployHistory(IReadOnlyList<DeployHistoryEvent> Events, long? Horizon = null)
{
    public bool IsComplete => Horizon is null;

    /// <summary>The events that can be trusted: all of them, or those at or after the horizon.</summary>
    public IReadOnlyList<DeployHistoryEvent> Window => Horizon is long h
        ? (Events ?? Array.Empty<DeployHistoryEvent>()).Where(e => e is not null && e.Sequence >= h).ToList()
        : Events ?? Array.Empty<DeployHistoryEvent>();
}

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

    /// <summary>An explicit target that cannot be right: it is the release being rolled back, or
    /// the named bad release is not the one running in production.</summary>
    public const string OutcomeInvalidTarget = "invalid_target";

    /// <summary><see cref="CheckStillLive"/>: the release to roll back is still running.</summary>
    public const string LiveUnchanged = "unchanged";

    /// <summary><see cref="CheckStillLive"/>: another release went live (a deploy or a rollback)
    /// since the target was chosen.</summary>
    public const string LiveSuperseded = "superseded";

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

    /// <summary>
    /// Resolves from a history that may have been cut short. Only <see cref="DeployHistory.Window"/>
    /// is read; when the history is incomplete, an answer that could depend on older events (no
    /// known-good release found, or no live release in the window) is a failed read, never
    /// "nothing found".
    /// A non-empty <paramref name="requestedTarget"/> is checked with <see cref="ResolveExplicit"/>.
    /// </summary>
    public static RollbackTargetResolution ResolveWithin(
        DeployHistory history, string repository, string? badRef, Mode mode, string? requestedTarget = null)
    {
        var window = history?.Window ?? Array.Empty<DeployHistoryEvent>();
        var resolution = string.IsNullOrWhiteSpace(requestedTarget)
            ? Resolve(window, repository, badRef, mode)
            : ResolveExplicit(window, repository, requestedTarget, badRef);
        if (history is { IsComplete: false }
            && (resolution.Outcome == OutcomeNoKnownGood || LiveRelease(window, repository).Length == 0))
            return QueryFailed("the deploy history is longer than Tamma reads back, so older releases could not be checked");
        return resolution;
    }

    /// <summary>
    /// A target the caller named. The release being rolled back is still read from the history
    /// (the live one), so the rollback event names it and a later lookup never goes back to it.
    /// Refused when the target is that release, or when a named bad release is not the live one.
    /// With no production history, the caller's bad release (if any) is kept as given.
    /// </summary>
    public static RollbackTargetResolution ResolveExplicit(
        IEnumerable<DeployHistoryEvent> history, string repository, string requestedTarget, string? badRef)
    {
        var events = InRepository(history, repository);
        var target = (requestedTarget ?? "").Trim();
        var live = LiveRelease(events, repository);
        var bad = (badRef ?? "").Trim();

        if (live.Length > 0)
        {
            if (bad.Length == 0) bad = live;
            else if (!string.Equals(bad, live, StringComparison.Ordinal))
                return Invalid(bad, $"{bad} is not the release running in production ({live})");
        }
        if (target.Length == 0)
            return Invalid(bad, "no target given");
        if (string.Equals(target, bad, StringComparison.Ordinal))
            return Invalid(bad, $"the target {target} is the release being rolled back");

        var deployOfTarget = events.FirstOrDefault(e => e.Type == StageSuccessType && Tag(e, "mergeSha") == target);
        return Resolved(target, deployOfTarget?.EventId ?? "", bad, events);
    }

    /// <summary>The release running in production: the newest production deploy success, or
    /// rollback success that names its target. Empty when none is recorded.</summary>
    public static string LiveRelease(IEnumerable<DeployHistoryEvent> history, string repository)
    {
        var live = InRepository(history, repository).FirstOrDefault(IsLiveEvent);
        return live is null ? "" : LiveRefOf(live);
    }

    /// <summary>
    /// After the approval wait: is <paramref name="expectedLive"/> still the release running in
    /// production? <see cref="LiveUnchanged"/>, <see cref="LiveSuperseded"/>, or
    /// <see cref="OutcomeQueryFailed"/> when a cut-short history has no live release to compare.
    /// </summary>
    public static string CheckStillLive(DeployHistory history, string repository, string? expectedLive)
    {
        var window = history?.Window ?? Array.Empty<DeployHistoryEvent>();
        var live = LiveRelease(window, repository);
        if (live.Length == 0 && history is { IsComplete: false })
            return OutcomeQueryFailed;
        return string.Equals(live, (expectedLive ?? "").Trim(), StringComparison.Ordinal) ? LiveUnchanged : LiveSuperseded;
    }

    private static List<DeployHistoryEvent> InRepository(IEnumerable<DeployHistoryEvent> history, string repository)
        => (history ?? Array.Empty<DeployHistoryEvent>())
            .Where(e => e is not null && SameRepository(Tag(e, "repository"), repository))
            .OrderByDescending(e => e.Sequence)
            .ToList();

    private static bool IsLiveEvent(DeployHistoryEvent e)
        => (e.Type == StageSuccessType
            && string.Equals(Tag(e, "stage"), ProductionStage, StringComparison.OrdinalIgnoreCase)
            && Tag(e, "mergeSha").Length > 0)
           || (e.Type == RollbackSuccessType && Data(e, "targetRef").Length > 0);

    private static RollbackTargetResolution Invalid(string bad, string reason)
        => new(OutcomeInvalidTarget, "", "", "", bad, reason);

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

    private static RollbackTargetResolution Resolved(
        string target, string fromEventId, string bad, IReadOnlyList<DeployHistoryEvent> events)
        => Resolved(target, new DeployHistoryEvent(0, fromEventId, "", new Dictionary<string, string>(), new Dictionary<string, string>()), bad, events);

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
