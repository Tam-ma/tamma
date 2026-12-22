namespace Tamma.Core.StatusAnswer;

/// <summary>
/// Step 3 (<c>reconcile</c>, <c>researcher</c>) — deterministic reconciliation rules:
/// <list type="number">
///   <item>When sources disagree, the <b>live source wins</b> over docs and PR bodies.</item>
///   <item>A direct read of a PR or tracker issue <b>beats recorded events</b> about it: a check that
///     passed does not make an open PR done.</item>
///   <item>Among live sources for the same subject, the <b>newest event wins</b> over older ones
///     (higher DCB <see cref="StatusSourceRecord.SequenceNumber"/> when both are sequenced, else newer
///     <see cref="StatusSourceRecord.ObservedAt"/>, with terminal states breaking exact ties).</item>
///   <item>Every stale doc, PR body, or label that disagrees with the winning live source is listed
///     as a <see cref="StaleArtifact"/> for Step 5 (<c>fix-stale</c>).</item>
/// </list>
/// </summary>
public static class StatusAnswerReconciler
{
    private static readonly HashSet<string> DoneStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "done", "decided", "approved", "accepted", "merged", "completed", "closed", "resolved", "finished", "shipped",
    };

    private static readonly HashSet<string> WaitingStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "waiting", "awaiting_approval", "awaiting_answer", "awaiting_review", "pending", "blocked", "needs_human", "suspended", "paused", "escalated", "open_question",
    };

    private static readonly HashSet<string> NextStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "running", "working", "in_progress", "queued", "started", "todo", "to_do", "planned", "open", "draft", "backlog", "ready",
    };

    private static readonly HashSet<string> InformationalStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "recorded", "succeeded",
    };

    /// <summary>Work that no longer counts: not shown for a broad question.</summary>
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "cancelled", "canceled", "superseded", "expired", "dismissed",
    };

    private static readonly HashSet<string> StoppedOrFailedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "stopped", "failed", "faulted", "rejected", "terminated", "timed_out",
    };

    public static ReconcileResult Reconcile(
        IReadOnlyList<StatusSourceRecord> gatheredSources,
        IReadOnlyList<StatusSourceKind> checkedSourceKinds)
    {
        ArgumentNullException.ThrowIfNull(gatheredSources);
        ArgumentNullException.ThrowIfNull(checkedSourceKinds);

        var readIds = gatheredSources
            .Where(s => !string.IsNullOrWhiteSpace(s.SourceId))
            .Select(s => s.SourceId)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var facts = new List<ReconciledFact>();
        var staleArtifacts = new List<StaleArtifact>();

        var grouped = gatheredSources
            .GroupBy(s => NormalizeSubjectKey(s.SubjectKey), StringComparer.OrdinalIgnoreCase);

        foreach (var group in grouped)
        {
            var items = group.ToList();
            if (items.Count == 0) continue;

            var liveSources = items.Where(s => s.IsAuthoritativeLiveSource).ToList();
            var secondarySources = items.Where(s => !s.IsAuthoritativeLiveSource).ToList();

            // Rule 1: Authoritative live sources ALWAYS beat docs and PR bodies.
            var candidates = liveSources.Count > 0 ? liveSources : secondarySources;

            if (candidates.Any(s => s.Kind is StatusSourceKind.PullRequest or StatusSourceKind.TrackerIssue))
                candidates = candidates.Where(s => s.Kind != StatusSourceKind.EventStore).ToList();

            // An event that says nothing about the state ("recorded", one operation "succeeded")
            // does not hide an older one that does.
            if (candidates.Any(s => !InformationalStates.Contains(NormalizeState(s.State))))
                candidates = candidates.Where(s => !InformationalStates.Contains(NormalizeState(s.State))).ToList();

            // Rule 2: Newest event wins over older ones.
            var ordered = candidates
                .OrderByDescending(s => s.SequenceNumber.HasValue && candidates.All(c => c.SequenceNumber.HasValue)
                    ? s.SequenceNumber!.Value
                    : 0L)
                .ThenByDescending(s => s.ObservedAt)
                .ThenByDescending(s => s.SequenceNumber ?? long.MinValue)
                .ThenByDescending(s => AuthorityRank(s.Kind))
                .ThenByDescending(s => StateFinalityRank(s.State))
                .ToList();

            var winner = ordered[0];
            var superseded = items.Where(s => !ReferenceEquals(s, winner)).ToList();

            var section = ClassifySection(winner);
            var waitingOn = section == "waiting" ? winner.WaitingOn : null;
            var nextAction = !string.IsNullOrWhiteSpace(winner.NextStep)
                ? winner.NextStep
                : DefaultNextStep(winner, section);

            facts.Add(new ReconciledFact(
                SubjectKey: winner.SubjectKey,
                WinningSource: winner,
                SupersededSources: superseded,
                Section: section,
                WaitingOn: waitingOn,
                NextAction: nextAction));

            // Rule 3: a doc, PR body, or label is stale only when the live source has reached a final
            // state (merged, decided, closed, failed...) that it disagrees with. An open PR whose body
            // says "waiting for review" is accurate, not stale.
            if (winner.IsAuthoritativeLiveSource && StateFinalityRank(winner.State) == 2)
            {
                foreach (var secondary in secondarySources)
                {
                    if (!StatesAgree(winner.State, secondary.State))
                    {
                        var artifactKind = string.IsNullOrWhiteSpace(secondary.ArtifactKind)
                            ? "pr-body"
                            : secondary.ArtifactKind!;
                        var recommendedAction = artifactKind switch
                        {
                            "pr-body" => "update-pr-body",
                            "doc-label" => "update-doc-label",
                            _ => "open-followup",
                        };

                        staleArtifacts.Add(new StaleArtifact(
                            ArtifactSourceId: secondary.SourceId,
                            ArtifactKind: artifactKind,
                            ArtifactTitle: secondary.Title,
                            ArtifactLink: secondary.Link,
                            StaleClaim: string.IsNullOrWhiteSpace(secondary.Summary)
                                ? StatusAnswerWords.State(secondary.State, arabic: false) : secondary.Summary,
                            AuthoritativeSourceId: winner.SourceId,
                            AuthoritativeLink: winner.Link,
                            AuthoritativeState: winner.State,
                            RecommendedAction: recommendedAction,
                            Repository: secondary.Repository ?? winner.Repository,
                            PullRequestNumber: secondary.PullRequestNumber ?? winner.PullRequestNumber,
                            IssueId: secondary.IssueId ?? winner.IssueId));
                    }
                }
            }
        }

        return new ReconcileResult(
            Facts: facts,
            StaleArtifacts: staleArtifacts,
            ReadSourceIds: readIds,
            CheckedSourceKinds: checkedSourceKinds.Distinct().ToList());
    }

    internal static bool StatesAgree(string stateA, string stateB)
    {
        var a = NormalizeState(stateA);
        var b = NormalizeState(stateB);
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            return true;

        // Treat synonyms within the same terminal bucket (e.g. decided == approved == accepted) as agreeing,
        // while awaiting_approval vs decided clearly disagree.
        if (DoneStates.Contains(a) && DoneStates.Contains(b)) return true;
        if (WaitingStates.Contains(a) && WaitingStates.Contains(b)) return true;
        return false;
    }

    public static string ClassifySection(StatusSourceRecord winner)
    {
        var state = NormalizeState(winner.State);
        if (EndedStates.Contains(state))
            return "other";
        if (WaitingStates.Contains(state) || !string.IsNullOrWhiteSpace(winner.WaitingOn))
            return "waiting";
        if (DoneStates.Contains(state))
            return "done";
        if (StoppedOrFailedStates.Contains(state))
            return "waiting";
        // An unknown state is said as it is, never guessed into "next".
        return NextStates.Contains(state) ? "next" : "other";
    }

    /// <summary>Done, failed or cancelled.</summary>
    public static bool IsFinal(string state) => StateFinalityRank(state) == 2;

    /// <summary>Cancelled or replaced work.</summary>
    internal static bool HasEnded(string state) => EndedStates.Contains(NormalizeState(state));

    internal static bool HasFailed(string state) => StoppedOrFailedStates.Contains(NormalizeState(state));

    private static string DefaultNextStep(StatusSourceRecord winner, string section) => section switch
    {
        "waiting" when !string.IsNullOrWhiteSpace(winner.WaitingOn) =>
            $"{winner.Title}: continues after {StatusAnswerWords.Who(winner.WaitingOn, arabic: false)}{(winner.WaitingOn == StatusAnswerWords.OutsideStep ? string.Empty : " acts")}.",
        "waiting" => $"{winner.Title}: someone needs to look at why it is \"{StatusAnswerWords.State(winner.State, arabic: false)}\".",
        "done" => $"{winner.Title}: nothing to do.",
        _ => $"{winner.Title}: goes on by itself.",
    };

    private static int AuthorityRank(StatusSourceKind kind) => kind switch
    {
        StatusSourceKind.DecisionBoard => 7,
        StatusSourceKind.ApprovalHistory => 6,
        StatusSourceKind.EventStore => 5,
        StatusSourceKind.WorkflowRun => 4,
        StatusSourceKind.PullRequest => 3,
        StatusSourceKind.TrackerIssue => 2,
        StatusSourceKind.ThreadHistory => 1,
        StatusSourceKind.DocOrPrBody => 0,
        _ => 0,
    };

    private static int StateFinalityRank(string state)
    {
        var normalized = NormalizeState(state);
        if (DoneStates.Contains(normalized) || StoppedOrFailedStates.Contains(normalized) || EndedStates.Contains(normalized))
            return 2;
        if (WaitingStates.Contains(normalized))
            return 1;
        return 0;
    }

    private static string NormalizeState(string? state) =>
        (state ?? string.Empty).Trim().Replace(' ', '_').Replace('-', '_').ToLowerInvariant();

    private static string NormalizeSubjectKey(string? key) =>
        string.IsNullOrWhiteSpace(key) ? "general" : key.Trim();
}
